pub mod coordinator;
pub mod excel_export;
pub mod txt_storage;

use std::collections::{HashMap, HashSet};
use std::fs::{self, OpenOptions};
use std::io::ErrorKind;
use std::path::{Path, PathBuf};
use std::sync::OnceLock;

use chrono::{DateTime, Local, Utc};
use regex::Regex;

use crate::captions::CaptionRow;
use crate::ipc::TranslationState;
use crate::minutes::txt_storage::{MinutesHeader, MinutesHeaderRole, MAX_FILE_SIZE_BYTES};

pub const MAX_COLLISION_ATTEMPTS: usize = 10_000;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ResolvedMinutesDir {
    pub path: PathBuf,
    pub used_fallback: bool,
    pub notice: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum MinutesPathError {
    ConfiguredNotWritable(String),
    DefaultNotWritable(String),
}

impl std::fmt::Display for MinutesPathError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            MinutesPathError::ConfiguredNotWritable(msg)
            | MinutesPathError::DefaultNotWritable(msg) => f.write_str(msg),
        }
    }
}

impl std::error::Error for MinutesPathError {}

/// 순수 함수: 설정된 회의록 폴더(`configured`), 실행 파일 폴더(`exe_dir`), 대체 문서 폴더(`fallback_docs_dir`),
/// 쓰기 가능 프로브(`probe`)를 받아 실제 사용할 회의록 디렉터리를 결정한다.
/// - `configured`가 비어 있지 않으면 해당 경로만 사용하며 실패 시 절대 폴백하지 않는다.
/// - `configured`가 None/공백이면 `<exe_dir>\meeting`을 우선 사용하고, `PermissionDenied` 등 기본 쓰기 불가 시
///   `fallback_docs_dir`로 폴백 + 알림 문구를 반환한다.
pub fn resolve_minutes_directory_pure<F>(
    configured: Option<&str>,
    exe_dir: Option<&Path>,
    fallback_docs_dir: Option<&Path>,
    mut probe: F,
) -> Result<ResolvedMinutesDir, MinutesPathError>
where
    F: FnMut(&Path) -> Result<(), ErrorKind>,
{
    if let Some(raw) = configured.map(str::trim).filter(|s| !s.is_empty()) {
        let target = PathBuf::from(raw);
        return match probe(&target) {
            Ok(()) => Ok(ResolvedMinutesDir {
                path: target,
                used_fallback: false,
                notice: None,
            }),
            Err(_) => Err(MinutesPathError::ConfiguredNotWritable(
                "지정된 회의록 저장 폴더에 쓸 수 없습니다 — [설정]에서 폴더와 권한을 확인하세요."
                    .to_string(),
            )),
        };
    }

    if let Some(ed) = exe_dir {
        let primary = ed.join("meeting");
        match probe(&primary) {
            Ok(()) => {
                return Ok(ResolvedMinutesDir {
                    path: primary,
                    used_fallback: false,
                    notice: None,
                });
            }
            Err(ErrorKind::PermissionDenied) | Err(_) => {
                if let Some(fb) = fallback_docs_dir {
                    if probe(fb).is_ok() {
                        return Ok(ResolvedMinutesDir {
                            path: fb.to_path_buf(),
                            used_fallback: true,
                            notice: Some(format!(
                                "기본 폴더에 쓰기 권한이 없어 대체 폴더를 사용합니다: {}",
                                fb.display()
                            )),
                        });
                    }
                }
                return Err(MinutesPathError::DefaultNotWritable(
                    "회의록 저장 폴더를 만들거나 쓸 수 없습니다 — [설정]에서 저장 폴더를 지정하세요."
                        .to_string(),
                ));
            }
        }
    }

    if let Some(fb) = fallback_docs_dir {
        if probe(fb).is_ok() {
            return Ok(ResolvedMinutesDir {
                path: fb.to_path_buf(),
                used_fallback: true,
                notice: Some(format!(
                    "기본 폴더를 확인할 수 없어 대체 폴더를 사용합니다: {}",
                    fb.display()
                )),
            });
        }
    }

    Err(MinutesPathError::DefaultNotWritable(
        "회의록 저장 폴더를 만들거나 쓸 수 없습니다 — [설정]에서 저장 폴더를 지정하세요."
            .to_string(),
    ))
}

/// `%UserProfile%\Documents\ALI\Minutes` 경로 계산.
pub fn fallback_documents_minutes_dir() -> PathBuf {
    #[cfg(windows)]
    if let Some(docs) = get_documents_dir_win32() {
        return docs.join("ALI").join("Minutes");
    }
    let home = std::env::var_os("USERPROFILE")
        .or_else(|| std::env::var_os("HOME"))
        .map(PathBuf::from)
        .unwrap_or_else(std::env::temp_dir);
    home.join("Documents").join("ALI").join("Minutes")
}

#[cfg(windows)]
fn get_documents_dir_win32() -> Option<PathBuf> {
    use windows::Win32::System::Com::CoTaskMemFree;
    use windows::Win32::UI::Shell::{FOLDERID_Documents, SHGetKnownFolderPath, KF_FLAG_DEFAULT};

    unsafe {
        let ptr = SHGetKnownFolderPath(&FOLDERID_Documents, KF_FLAG_DEFAULT, None).ok()?;
        let mut len = 0usize;
        while *ptr.0.add(len) != 0 {
            len += 1;
        }
        let slice = std::slice::from_raw_parts(ptr.0, len);
        let s = String::from_utf16_lossy(slice);
        CoTaskMemFree(Some(ptr.0 as *const std::ffi::c_void));
        Some(PathBuf::from(s))
    }
}

/// 실제 파일시스템 프로브: 폴더 생성 후 임시 파일 쓰기/삭제가 가능한지 확인한다.
pub fn probe_directory_writable(dir: &Path) -> Result<(), ErrorKind> {
    fs::create_dir_all(dir).map_err(|e| e.kind())?;
    let probe_path = dir.join(format!(".ali-write-probe-{}.tmp", uuid::Uuid::new_v4().simple()));
    let file = OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(&probe_path)
        .map_err(|e| e.kind())?;
    drop(file);
    let _ = fs::remove_file(&probe_path);
    Ok(())
}

/// 런타임 회의록 저장 디렉터리 해석 (`ALI_MEETING_DIR` 개발용 오버라이드 포함).
pub fn resolve_minutes_directory(configured: Option<&str>) -> Result<ResolvedMinutesDir, MinutesPathError> {
    let configured_trimmed = configured.map(str::trim).filter(|s| !s.is_empty());
    if configured_trimmed.is_none() {
        if let Ok(override_dir) = std::env::var("ALI_MEETING_DIR") {
            let trimmed = override_dir.trim();
            if !trimmed.is_empty() {
                let target = PathBuf::from(trimmed);
                if probe_directory_writable(&target).is_ok() {
                    return Ok(ResolvedMinutesDir {
                        path: target,
                        used_fallback: false,
                        notice: None,
                    });
                }
            }
        }
    }

    let exe_dir = std::env::current_exe()
        .ok()
        .and_then(|p| p.parent().map(Path::to_path_buf));
    let fallback = fallback_documents_minutes_dir();

    resolve_minutes_directory_pure(
        configured_trimmed,
        exe_dir.as_deref(),
        Some(fallback.as_path()),
        probe_directory_writable,
    )
}

/// 부팅 UI 표기용 기본 회의록 디렉터리 추정(디스크 쓰기 프로브 없이).
pub fn display_resolved_minutes_dir(configured: Option<&str>) -> String {
    if let Some(raw) = configured.map(str::trim).filter(|s| !s.is_empty()) {
        return raw.to_string();
    }
    if let Ok(override_dir) = std::env::var("ALI_MEETING_DIR") {
        let trimmed = override_dir.trim();
        if !trimmed.is_empty() {
            return trimmed.to_string();
        }
    }
    if let Ok(exe) = std::env::current_exe() {
        if let Some(parent) = exe.parent() {
            return parent.join("meeting").to_string_lossy().into_owned();
        }
    }
    fallback_documents_minutes_dir().to_string_lossy().into_owned()
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MinutesLanguageClassification {
    pub is_foreign: bool,
    pub source_language_code: String,
    pub target_language_code: String,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MinutesEntry {
    pub sync_key: usize,
    pub timestamp: Option<DateTime<Utc>>,
    pub source_text: String,
    pub target_text: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MinutesSaveResult {
    pub classification: MinutesLanguageClassification,
    pub primary_path: PathBuf,
    pub secondary_path: Option<PathBuf>,
    pub entry_count: usize,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MinutesLoadKind {
    KoreanOnly,
    Paired,
    StandaloneText,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MinutesPairMatch {
    pub left_path: PathBuf,
    pub right_path: Option<PathBuf>,
    pub load_kind: MinutesLoadKind,
    pub source_language_code: String,
    pub target_language_code: String,
}

pub fn normalize_primary_tag(language_code: Option<&str>) -> String {
    let Some(raw) = language_code else {
        return String::new();
    };
    let trimmed = raw.trim().to_ascii_lowercase();
    if trimmed.is_empty() {
        return String::new();
    }
    let primary = trimmed.split(['-', '_']).next().unwrap_or("");
    if matches!(primary, "" | "und" | "auto" | "unknown") {
        return String::new();
    }
    match primary {
        "kor" => "ko",
        "eng" => "en",
        "jpn" => "ja",
        "zho" | "chi" | "cmn" | "yue" => "zh",
        "deu" | "ger" => "de",
        "fra" | "fre" => "fr",
        "spa" => "es",
        "ita" => "it",
        "por" => "pt",
        "rus" => "ru",
        "ara" => "ar",
        "hin" => "hi",
        "vie" => "vi",
        "tha" => "th",
        "ind" => "id",
        other => other,
    }
    .to_string()
}

pub fn classify_minutes_language(
    source_language_hint: Option<&str>,
    target_language: Option<&str>,
    rows: &[CaptionRow],
) -> MinutesLanguageClassification {
    let source_hint = normalize_primary_tag(source_language_hint);
    let mut normalized_target = normalize_primary_tag(target_language);
    if normalized_target.is_empty() {
        normalized_target = "ko".to_string();
    }

    let has_valid_translation = rows.iter().any(|row| {
        matches!(
            row.translation_state,
            TranslationState::Partial | TranslationState::Final
        ) && row
            .target_text
            .as_deref()
            .is_some_and(|t| !t.trim().is_empty() && !t.trim().eq_ignore_ascii_case(row.source_text.trim()))
    });

    let mut ko_count = 0usize;
    let mut non_ko_counts: HashMap<String, usize> = HashMap::new();
    let mut non_ko_sum = 0usize;
    for row in rows {
        let tag = normalize_primary_tag(row.source_language.as_deref());
        if tag.is_empty() {
            continue;
        }
        if tag == "ko" {
            ko_count += 1;
        } else {
            *non_ko_counts.entry(tag).or_insert(0) += 1;
            non_ko_sum += 1;
        }
    }
    let top_non_ko = non_ko_counts
        .into_iter()
        .max_by_key(|(_, c)| *c)
        .map(|(k, _)| k);

    if !source_hint.is_empty() {
        if has_valid_translation {
            let src_code = if source_hint != "ko" {
                source_hint
            } else {
                top_non_ko.unwrap_or_else(|| "ko".to_string())
            };
            return MinutesLanguageClassification {
                is_foreign: true,
                source_language_code: sanitize_lang_suffix(Some(&src_code)),
                target_language_code: sanitize_lang_suffix(Some(&normalized_target)),
            };
        }
        if source_hint == "ko" {
            return MinutesLanguageClassification {
                is_foreign: false,
                source_language_code: "ko".to_string(),
                target_language_code: "ko".to_string(),
            };
        }
        return MinutesLanguageClassification {
            is_foreign: true,
            source_language_code: sanitize_lang_suffix(Some(&source_hint)),
            target_language_code: sanitize_lang_suffix(Some(&normalized_target)),
        };
    }

    if ko_count + non_ko_sum > 0 {
        if has_valid_translation || non_ko_sum >= ko_count {
            let src_code = top_non_ko.unwrap_or_else(|| "ko".to_string());
            return MinutesLanguageClassification {
                is_foreign: true,
                source_language_code: sanitize_lang_suffix(Some(&src_code)),
                target_language_code: sanitize_lang_suffix(Some(&normalized_target)),
            };
        }
        return MinutesLanguageClassification {
            is_foreign: false,
            source_language_code: "ko".to_string(),
            target_language_code: "ko".to_string(),
        };
    }

    if has_valid_translation {
        return MinutesLanguageClassification {
            is_foreign: true,
            source_language_code: "auto".to_string(),
            target_language_code: sanitize_lang_suffix(Some(&normalized_target)),
        };
    }

    let (hangul_count, foreign_letter_count) = count_letter_distribution(rows);
    if foreign_letter_count > hangul_count || (hangul_count == 0 && foreign_letter_count > 0) {
        return MinutesLanguageClassification {
            is_foreign: true,
            source_language_code: "auto".to_string(),
            target_language_code: sanitize_lang_suffix(Some(&normalized_target)),
        };
    }

    MinutesLanguageClassification {
        is_foreign: false,
        source_language_code: "ko".to_string(),
        target_language_code: "ko".to_string(),
    }
}

fn count_letter_distribution(rows: &[CaptionRow]) -> (usize, usize) {
    let mut hangul = 0usize;
    let mut foreign = 0usize;
    for row in rows {
        for c in row.source_text.chars() {
            if is_hangul_char(c) {
                hangul += 1;
            } else if c.is_ascii_alphabetic() || c.is_alphabetic() {
                foreign += 1;
            }
        }
    }
    (hangul, foreign)
}

fn is_hangul_char(c: char) -> bool {
    matches!(c, '\u{AC00}'..='\u{D7AF}' | '\u{1100}'..='\u{11FF}' | '\u{3130}'..='\u{318F}')
}

fn valid_lang_suffix_regex() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"^[a-z]{2,3}(-[a-z0-9]{2,8})?$").expect("valid regex"))
}

fn trailing_lang_suffix_regex() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(r"(?i)^(.+)_([a-z]{2,3}(?:-[a-z0-9]{2,8})?|auto)\.txt$").expect("valid regex")
    })
}

fn whitelisted_primary_codes() -> &'static HashSet<&'static str> {
    static SET: OnceLock<HashSet<&'static str>> = OnceLock::new();
    SET.get_or_init(|| {
        [
            "ko", "en", "ja", "zh", "de", "fr", "es", "it", "pt", "ru", "ar", "hi", "vi", "th",
            "id", "nl", "pl", "tr", "sv", "da", "fi", "no", "nb", "nn", "cs", "el", "he", "uk",
            "ro", "hu", "bg", "hr", "sk", "sl", "sr", "et", "lv", "lt", "ms", "ta", "te", "bn",
            "ur", "fa", "sw", "tl", "ca", "eu", "gl", "auto", "src", "kor", "eng", "jpn", "zho",
            "deu", "fra", "spa", "ita", "por", "rus", "ara", "hin", "vie", "tha", "ind", "fil",
            "yue", "cmn",
        ]
        .into_iter()
        .collect()
    })
}

pub fn is_reserved_windows_name(name_or_filename: &str) -> bool {
    let trimmed = name_or_filename.trim();
    if trimmed.is_empty() {
        return false;
    }
    let file_only = Path::new(trimmed)
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or(trimmed)
        .trim_end_matches(['.', ' ']);
    let stem = file_only.split('.').next().unwrap_or(file_only);
    matches!(
        stem.to_ascii_uppercase().as_str(),
        "CON"
            | "PRN"
            | "AUX"
            | "NUL"
            | "COM1"
            | "COM2"
            | "COM3"
            | "COM4"
            | "COM5"
            | "COM6"
            | "COM7"
            | "COM8"
            | "COM9"
            | "LPT1"
            | "LPT2"
            | "LPT3"
            | "LPT4"
            | "LPT5"
            | "LPT6"
            | "LPT7"
            | "LPT8"
            | "LPT9"
    )
}

pub fn sanitize_lang_suffix(language_code: Option<&str>) -> String {
    let Some(raw) = language_code else {
        return "auto".to_string();
    };
    let normalized = raw.trim().to_ascii_lowercase();
    if normalized.is_empty() || normalized == "auto" {
        return "auto".to_string();
    }
    if !valid_lang_suffix_regex().is_match(&normalized) || is_reserved_windows_name(&normalized) {
        return "auto".to_string();
    }
    normalized
}

pub fn is_whitelisted_language_code(code: &str) -> bool {
    let normalized = code.trim().to_ascii_lowercase();
    if normalized.is_empty() || is_reserved_windows_name(&normalized) {
        return false;
    }
    if normalized == "auto" {
        return true;
    }
    if !valid_lang_suffix_regex().is_match(&normalized) {
        return false;
    }
    let primary = normalized.split('-').next().unwrap_or("");
    whitelisted_primary_codes().contains(primary)
}

pub fn strip_language_suffix(file_name: &str) -> String {
    let name_only = Path::new(file_name)
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("")
        .trim();
    if name_only.is_empty() {
        return String::new();
    }
    if let Some(caps) = trailing_lang_suffix_regex().captures(name_only) {
        if let Some(code) = caps.get(2) {
            if is_whitelisted_language_code(code.as_str()) {
                return caps.get(1).map(|m| m.as_str().to_string()).unwrap_or_default();
            }
        }
    }
    if name_only.len() >= 4 && name_only[name_only.len() - 4..].eq_ignore_ascii_case(".txt") {
        name_only[..name_only.len() - 4].to_string()
    } else {
        name_only.to_string()
    }
}

pub fn build_default_prefix(ts: DateTime<Utc>) -> String {
    format!(
        "ALI_{}",
        ts.with_timezone(&Local).format("%Y%m%d_%H%M%S")
    )
}

pub fn resolve_suffix_pair(classification: &MinutesLanguageClassification) -> (String, String) {
    let mut src = sanitize_lang_suffix(Some(&classification.source_language_code));
    let tgt = sanitize_lang_suffix(Some(&classification.target_language_code));
    if src.eq_ignore_ascii_case(&tgt) {
        src = if tgt.eq_ignore_ascii_case("src") {
            "orig".to_string()
        } else {
            "src".to_string()
        };
    }
    (src, tgt)
}

pub fn normalize_stem(stem: Option<&str>, fallback: DateTime<Utc>) -> String {
    let trimmed = stem.unwrap_or("").trim();
    if trimmed.is_empty() || is_reserved_windows_name(trimmed) {
        return build_default_prefix(fallback);
    }
    let sanitized: String = trimmed
        .chars()
        .map(|c| {
            if (c as u32) < 0x20
                || matches!(c, '<' | '>' | ':' | '"' | '/' | '\\' | '|' | '?' | '*')
            {
                '_'
            } else {
                c
            }
        })
        .collect();
    let trimmed_end = sanitized.trim_end_matches(['.', ' ']);
    if trimmed_end.is_empty() || is_reserved_windows_name(trimmed_end) {
        build_default_prefix(fallback)
    } else {
        trimmed_end.to_string()
    }
}

pub fn resolve_unique_paths(
    directory: &Path,
    base_prefix: Option<&str>,
    classification: &MinutesLanguageClassification,
) -> std::io::Result<(PathBuf, Option<PathBuf>)> {
    let safe_prefix = normalize_stem(base_prefix, Utc::now());
    let (src, tgt) = resolve_suffix_pair(classification);

    for attempt in 1..=MAX_COLLISION_ATTEMPTS {
        let prefix = if attempt == 1 {
            safe_prefix.clone()
        } else {
            format!("{safe_prefix}-{attempt}")
        };

        if !classification.is_foreign {
            let single = directory.join(format!("{prefix}_ko.txt"));
            if !single.exists() {
                return Ok((single, None));
            }
        } else {
            let primary = directory.join(format!("{prefix}_{src}.txt"));
            let secondary = directory.join(format!("{prefix}_{tgt}.txt"));
            if !primary.exists() && !secondary.exists() {
                return Ok((primary, Some(secondary)));
            }
        }
    }

    Err(std::io::Error::new(
        std::io::ErrorKind::AlreadyExists,
        "회의록 파일 이름 충돌이 너무 많아 저장 경로를 생성할 수 없습니다.",
    ))
}

pub fn resolve_target_paths(
    selected_file_path: &Path,
    classification: &MinutesLanguageClassification,
) -> std::io::Result<(PathBuf, Option<PathBuf>)> {
    let full = fs::canonicalize(
        selected_file_path
            .parent()
            .filter(|p| !p.as_os_str().is_empty())
            .unwrap_or_else(|| Path::new(".")),
    )
    .unwrap_or_else(|_| {
        selected_file_path
            .parent()
            .map(Path::to_path_buf)
            .unwrap_or_else(|| PathBuf::from("."))
    });
    let file_name = selected_file_path
        .file_name()
        .and_then(|s| s.to_str())
        .ok_or_else(|| std::io::Error::new(ErrorKind::InvalidInput, "대상 파일명을 확인할 수 없습니다."))?;
    let stripped = strip_language_suffix(file_name);
    let safe_stem = normalize_stem(Some(&stripped), Utc::now());

    if !classification.is_foreign {
        return Ok((full.join(format!("{safe_stem}_ko.txt")), None));
    }

    let (src, tgt) = resolve_suffix_pair(classification);
    Ok((
        full.join(format!("{safe_stem}_{src}.txt")),
        Some(full.join(format!("{safe_stem}_{tgt}.txt"))),
    ))
}

fn is_within_header_scan_limit(path: &Path) -> bool {
    fs::metadata(path)
        .map(|m| m.is_file() && m.len() <= MAX_FILE_SIZE_BYTES)
        .unwrap_or(false)
}

fn try_resolve_safe_sibling(
    directory: &Path,
    selected_full_path: &Path,
    raw_pair_file_name: &str,
) -> Option<(PathBuf, MinutesHeader)> {
    let trimmed = raw_pair_file_name.trim();
    if trimmed.is_empty() || trimmed == "." || trimmed == ".." {
        return None;
    }

    // 경로 구분자, 절대경로, 드라이브 접두 등 경로 순회 시도를 즉시 차단한다.
    if trimmed.contains(['/', '\\', ':']) {
        return None;
    }
    let name_only = Path::new(trimmed).file_name().and_then(|s| s.to_str())?;
    if name_only != trimmed {
        return None;
    }

    let candidate = directory.join(trimmed);
    let candidate_dir = candidate.parent()?;
    if !paths_equal_ci(candidate_dir, directory) || paths_equal_ci(&candidate, selected_full_path) {
        return None;
    }
    if !is_within_header_scan_limit(&candidate) {
        return None;
    }

    let header = MinutesHeader::try_read_from_file(&candidate)?;
    if header.role == MinutesHeaderRole::KoreanOnly {
        return None;
    }
    Some((candidate, header))
}

fn paths_equal_ci(a: &Path, b: &Path) -> bool {
    a.to_string_lossy()
        .eq_ignore_ascii_case(&b.to_string_lossy())
}

fn is_korean_only_candidate(file_name: &str, header: Option<&MinutesHeader>) -> bool {
    if header.is_some_and(|h| h.role == MinutesHeaderRole::KoreanOnly) {
        return true;
    }
    if file_name.len() >= 7 && file_name[file_name.len() - 7..].eq_ignore_ascii_case("_ko.txt") {
        return true;
    }
    header.is_some_and(|h| {
        h.role == MinutesHeaderRole::Target
            && h.language_code
                .as_deref()
                .is_some_and(|l| l.eq_ignore_ascii_case("ko"))
    })
}

fn extract_lang_from_header_or_path(
    header: Option<&MinutesHeader>,
    path: &Path,
    fallback: &str,
) -> String {
    if let Some(lang) = header.and_then(|h| h.language_code.as_deref()).filter(|l| !l.is_empty()) {
        return sanitize_lang_suffix(Some(lang));
    }
    if let Some(name) = path.file_name().and_then(|s| s.to_str()) {
        if let Some(caps) = trailing_lang_suffix_regex().captures(name) {
            if let Some(code) = caps.get(2) {
                if is_whitelisted_language_code(code.as_str()) {
                    return sanitize_lang_suffix(Some(code.as_str()));
                }
            }
        }
    }
    fallback.to_string()
}

fn build_paired_match(
    selected_path: &Path,
    selected_header: Option<&MinutesHeader>,
    partner_path: PathBuf,
    partner_header: MinutesHeader,
) -> MinutesPairMatch {
    let selected_role = selected_header.map(|h| h.role);
    let selected_is_right = if selected_role == Some(MinutesHeaderRole::Target)
        && partner_header.role == MinutesHeaderRole::Source
    {
        true
    } else if selected_role == Some(MinutesHeaderRole::Source)
        && partner_header.role == MinutesHeaderRole::Target
    {
        false
    } else if partner_header.role == MinutesHeaderRole::Source {
        true
    } else if partner_header.role == MinutesHeaderRole::Target {
        false
    } else {
        let sel_name = selected_path.to_string_lossy();
        let part_name = partner_path.to_string_lossy();
        sel_name.to_ascii_lowercase().ends_with("_ko.txt")
            && !part_name.to_ascii_lowercase().ends_with("_ko.txt")
    };

    let (left_path, right_path, left_header, right_header) = if selected_is_right {
        (
            partner_path,
            selected_path.to_path_buf(),
            Some(partner_header),
            selected_header.cloned(),
        )
    } else {
        (
            selected_path.to_path_buf(),
            partner_path,
            selected_header.cloned(),
            Some(partner_header),
        )
    };

    let src_lang = extract_lang_from_header_or_path(left_header.as_ref(), &left_path, "auto");
    let tgt_lang = extract_lang_from_header_or_path(right_header.as_ref(), &right_path, "ko");

    MinutesPairMatch {
        left_path,
        right_path: Some(right_path),
        load_kind: MinutesLoadKind::Paired,
        source_language_code: src_lang,
        target_language_code: tgt_lang,
    }
}

pub fn find_pair(selected_path: &Path) -> std::io::Result<MinutesPairMatch> {
    let directory = selected_path
        .parent()
        .filter(|p| !p.as_os_str().is_empty())
        .unwrap_or_else(|| Path::new("."));
    let selected_name = selected_path
        .file_name()
        .and_then(|s| s.to_str())
        .ok_or_else(|| std::io::Error::new(ErrorKind::InvalidInput, "파일 경로를 확인할 수 없습니다."))?;

    let selected_header = if is_within_header_scan_limit(selected_path) {
        MinutesHeader::try_read_from_file(selected_path)
    } else {
        None
    };

    // 1순위: 헤더의 `짝: <fileName>` 검증
    if let Some(raw_pair) = selected_header
        .as_ref()
        .and_then(|h| h.pair_file_name.as_deref())
        .filter(|s| !s.is_empty())
    {
        if let Some((partner_path, partner_header)) =
            try_resolve_safe_sibling(directory, selected_path, raw_pair)
        {
            return Ok(build_paired_match(
                selected_path,
                selected_header.as_ref(),
                partner_path,
                partner_header,
            ));
        }
    }

    // 2순위: 허용 언어 접미사 + 동일 이름 줄기 + 후보 파일의 ALI 원문/번역 헤더 확인
    if let Some(sel_caps) = trailing_lang_suffix_regex().captures(selected_name) {
        let sel_suffix = sel_caps.get(2).map(|m| m.as_str()).unwrap_or("");
        if is_whitelisted_language_code(sel_suffix)
            && selected_header.as_ref().map(|h| h.role) != Some(MinutesHeaderRole::KoreanOnly)
        {
            let base_stem = sel_caps.get(1).map(|m| m.as_str()).unwrap_or("");
            let desired_partner_role = match selected_header.as_ref().map(|h| h.role) {
                Some(MinutesHeaderRole::Source) => Some(MinutesHeaderRole::Target),
                Some(MinutesHeaderRole::Target) => Some(MinutesHeaderRole::Source),
                _ => None,
            };

            let mut best: Option<(PathBuf, MinutesHeader)> = None;
            if let Ok(entries) = fs::read_dir(directory) {
                for entry in entries.flatten() {
                    let cand_path = entry.path();
                    if paths_equal_ci(&cand_path, selected_path) {
                        continue;
                    }
                    let Some(cand_name) = cand_path.file_name().and_then(|s| s.to_str()) else {
                        continue;
                    };
                    if !cand_name.to_ascii_lowercase().ends_with(".txt") {
                        continue;
                    }
                    let Some(cand_caps) = trailing_lang_suffix_regex().captures(cand_name) else {
                        continue;
                    };
                    let cand_stem = cand_caps.get(1).map(|m| m.as_str()).unwrap_or("");
                    if !cand_stem.eq_ignore_ascii_case(base_stem) {
                        continue;
                    }
                    let cand_suffix = cand_caps
                        .get(2)
                        .map(|m| m.as_str().to_ascii_lowercase())
                        .unwrap_or_default();
                    if !is_whitelisted_language_code(&cand_suffix) {
                        continue;
                    }
                    if !is_within_header_scan_limit(&cand_path) {
                        continue;
                    }
                    let Some(cand_header) = MinutesHeader::try_read_from_file(&cand_path) else {
                        continue;
                    };
                    if !matches!(
                        cand_header.role,
                        MinutesHeaderRole::Source | MinutesHeaderRole::Target
                    ) {
                        continue;
                    }
                    if let Some(desired) = desired_partner_role {
                        if cand_header.role != desired {
                            continue;
                        }
                    }
                    if best.is_none() || cand_suffix == "ko" {
                        let is_ko = cand_suffix == "ko";
                        best = Some((cand_path, cand_header));
                        if is_ko {
                            break;
                        }
                    }
                }
            }

            if let Some((partner_path, partner_header)) = best {
                return Ok(build_paired_match(
                    selected_path,
                    selected_header.as_ref(),
                    partner_path,
                    partner_header,
                ));
            }
        }
    }

    // 3순위: _ko.txt 또는 한국어 단독 헤더
    if is_korean_only_candidate(selected_name, selected_header.as_ref()) {
        return Ok(MinutesPairMatch {
            left_path: selected_path.to_path_buf(),
            right_path: None,
            load_kind: MinutesLoadKind::KoreanOnly,
            source_language_code: "ko".to_string(),
            target_language_code: "ko".to_string(),
        });
    }

    // 4순위: StandaloneText
    let standalone_lang = if let Some(hl) = selected_header
        .as_ref()
        .and_then(|h| h.language_code.as_deref())
        .filter(|s| !s.is_empty())
    {
        sanitize_lang_suffix(Some(hl))
    } else if let Some(caps) = trailing_lang_suffix_regex().captures(selected_name) {
        let suf = caps.get(2).map(|m| m.as_str()).unwrap_or("");
        if is_whitelisted_language_code(suf) {
            sanitize_lang_suffix(Some(suf))
        } else {
            "auto".to_string()
        }
    } else {
        "auto".to_string()
    };

    Ok(MinutesPairMatch {
        left_path: selected_path.to_path_buf(),
        right_path: None,
        load_kind: MinutesLoadKind::StandaloneText,
        source_language_code: standalone_lang,
        target_language_code: "ko".to_string(),
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resolve_minutes_directory_pure_handles_exe_dir_fallback_and_configured_no_fallback() {
        let exe_dir = Path::new(r"C:\Program Files\ALI");
        let docs_dir = Path::new(r"C:\Users\Test\Documents\ALI\Minutes");

        // 1. 미지정 + exe_dir\meeting 쓰기 가능 -> <exe_dir>\meeting
        let ok = resolve_minutes_directory_pure(None, Some(exe_dir), Some(docs_dir), |_| Ok(()))
            .unwrap();
        assert_eq!(ok.path, exe_dir.join("meeting"));
        assert!(!ok.used_fallback);
        assert!(ok.notice.is_none());

        // 2. 미지정 + exe_dir\meeting PermissionDenied -> Documents\ALI\Minutes 폴백 + 알림
        let fb = resolve_minutes_directory_pure(
            Some("   "),
            Some(exe_dir),
            Some(docs_dir),
            |p| {
                if p == exe_dir.join("meeting") {
                    Err(ErrorKind::PermissionDenied)
                } else {
                    Ok(())
                }
            },
        )
        .unwrap();
        assert_eq!(fb.path, docs_dir);
        assert!(fb.used_fallback);
        assert!(fb.notice.is_some());

        // 3. 사용자 지정 경로 실패 시 폴백 금지 + 오류
        let err = resolve_minutes_directory_pure(
            Some(r"D:\ReadOnly\Minutes"),
            Some(exe_dir),
            Some(docs_dir),
            |p| {
                if p == Path::new(r"D:\ReadOnly\Minutes") {
                    Err(ErrorKind::PermissionDenied)
                } else {
                    Ok(())
                }
            },
        )
        .unwrap_err();
        assert!(matches!(err, MinutesPathError::ConfiguredNotWritable(_)));
    }
}
