use std::collections::{HashMap, VecDeque};
use std::fs::{self, File};
use std::io::{BufRead, BufReader, Read};
use std::path::{Path, PathBuf};
use std::sync::OnceLock;

use chrono::{DateTime, Duration as ChronoDuration, Local, NaiveDate, NaiveDateTime, NaiveTime, TimeZone, Utc};
use regex::Regex;

use crate::captions::{CaptionRow, CaptionSegment};
use crate::ipc::{CaptionState, TranslationState};
use crate::minutes::{
    build_default_prefix, classify_minutes_language, find_pair, resolve_unique_paths,
    sanitize_lang_suffix, MinutesEntry, MinutesLanguageClassification, MinutesLoadKind,
    MinutesSaveResult,
};

pub const MAX_FILE_SIZE_BYTES: u64 = 50 * 1024 * 1024;
pub const MAX_HEADER_SCAN_BYTES: usize = 4096;
pub const MISSING_TRANSLATION_MARKER: &str = "(번역 없음)";
pub const UNREADABLE_FORMAT_MESSAGE: &str = "회의록 파일 형식을 읽을 수 없습니다.";
const CONTINUATION_PREFIX: &str = "  | ";
const HEADER_PREFIX: &str = "# Auto Language Interpreter (ALI)";

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MinutesHeaderRole {
    Unknown,
    KoreanOnly,
    Source,
    Target,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MinutesHeader {
    pub started_at: Option<DateTime<Utc>>,
    pub role: MinutesHeaderRole,
    pub language_code: Option<String>,
    pub pair_file_name: Option<String>,
}

impl MinutesHeader {
    pub fn try_read_from_file(path: &Path) -> Option<Self> {
        let file = File::open(path).ok()?;
        let mut buf = Vec::with_capacity(MAX_HEADER_SCAN_BYTES);
        file.take(MAX_HEADER_SCAN_BYTES as u64)
            .read_to_end(&mut buf)
            .ok()?;
        if buf.is_empty() {
            return None;
        }
        let text = String::from_utf8_lossy(&buf);
        let stripped = text.trim_start_matches('\u{FEFF}');
        for line in stripped.lines().take(5) {
            let trimmed = line.trim_end_matches('\r');
            if trimmed.trim().is_empty() {
                continue;
            }
            return Self::try_parse(trimmed);
        }
        None
    }

    pub fn try_parse(line: &str) -> Option<Self> {
        let line = line.trim_start_matches('\u{FEFF}');
        if !line.starts_with(HEADER_PREFIX) {
            return None;
        }

        static ROLE_LANG_RE: OnceLock<Regex> = OnceLock::new();
        let role_lang_re = ROLE_LANG_RE.get_or_init(|| {
            Regex::new(r"^(원문|번역|한국어 단독)\s*\(([^)]+)\)$").expect("valid regex")
        });

        let mut started_at: Option<DateTime<Utc>> = None;
        let mut role = MinutesHeaderRole::Unknown;
        let mut language_code: Option<String> = None;
        let mut pair_file_name: Option<String> = None;

        for part in line.split('|').map(str::trim) {
            if let Some(raw) = part.strip_prefix("시작:") {
                let raw = raw.trim();
                if let Ok(naive) = NaiveDateTime::parse_from_str(raw, "%Y-%m-%d %H:%M:%S") {
                    started_at = Some(local_naive_to_utc(naive));
                }
            } else if let Some(raw) = part.strip_prefix("구분:") {
                let raw = raw.trim();
                if let Some(caps) = role_lang_re.captures(raw) {
                    role = match &caps[1] {
                        "원문" => MinutesHeaderRole::Source,
                        "번역" => MinutesHeaderRole::Target,
                        "한국어 단독" => MinutesHeaderRole::KoreanOnly,
                        _ => MinutesHeaderRole::Unknown,
                    };
                    language_code = Some(caps[2].trim().to_string());
                }
            } else if let Some(raw) = part.strip_prefix("짝:") {
                pair_file_name = Some(raw.trim().to_string());
            }
        }

        Some(Self {
            started_at,
            role,
            language_code,
            pair_file_name,
        })
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MinutesLine {
    pub sync_key: Option<usize>,
    pub timestamp: DateTime<Utc>,
    pub text: String,
}

#[derive(Debug, Clone)]
pub struct MinutesLoadResult {
    pub classification: MinutesLanguageClassification,
    pub segments: Vec<CaptionSegment>,
    pub primary_path: PathBuf,
    pub secondary_path: Option<PathBuf>,
}

fn local_naive_to_utc(naive: NaiveDateTime) -> DateTime<Utc> {
    match Local.from_local_datetime(&naive) {
        chrono::LocalResult::Single(dt) => dt.with_timezone(&Utc),
        chrono::LocalResult::Ambiguous(early, _) => early.with_timezone(&Utc),
        chrono::LocalResult::None => Utc.from_utc_datetime(&naive),
    }
}

pub fn to_entries(rows: &[CaptionRow]) -> Vec<MinutesEntry> {
    rows.iter()
        .enumerate()
        .map(|(i, row)| {
            let has_target = matches!(
                row.translation_state,
                TranslationState::Partial | TranslationState::Final
            ) && row
                .target_text
                .as_deref()
                .is_some_and(|t| !t.trim().is_empty());
            MinutesEntry {
                sync_key: i + 1,
                timestamp: Some(row.source_finalized_at.unwrap_or(row.updated_at)),
                source_text: row.source_text.clone(),
                target_text: if has_target {
                    row.target_text.clone()
                } else {
                    None
                },
            }
        })
        .collect()
}

pub fn save(
    directory: &Path,
    classification: &MinutesLanguageClassification,
    rows: &[CaptionRow],
    prefix: Option<&str>,
    session_start: Option<DateTime<Utc>>,
) -> std::io::Result<MinutesSaveResult> {
    let entries = to_entries(rows);
    let effective_start = resolve_session_start(&entries, session_start);
    let effective_prefix = prefix
        .filter(|s| !s.trim().is_empty())
        .map(str::to_string)
        .unwrap_or_else(|| build_default_prefix(effective_start));
    let (primary_path, secondary_path) =
        resolve_unique_paths(directory, Some(&effective_prefix), classification)?;
    save_to_paths(
        &primary_path,
        secondary_path.as_deref(),
        classification,
        &entries,
        Some(effective_start),
    )
}

pub fn save_to_paths(
    primary_path: &Path,
    secondary_path: Option<&Path>,
    classification: &MinutesLanguageClassification,
    entries: &[MinutesEntry],
    session_start: Option<DateTime<Utc>>,
) -> std::io::Result<MinutesSaveResult> {
    if classification.is_foreign && secondary_path.is_none() {
        return Err(std::io::Error::new(
            std::io::ErrorKind::InvalidInput,
            "이중언어 저장에는 보조 파일 경로가 필요합니다.",
        ));
    }

    if let Some(parent) = primary_path.parent() {
        fs::create_dir_all(parent)?;
    }
    if let Some(sec) = secondary_path {
        if let Some(parent) = sec.parent() {
            fs::create_dir_all(parent)?;
        }
    }

    let effective_start = resolve_session_start(entries, session_start);
    let pair_for_primary = secondary_path
        .and_then(|p| p.file_name())
        .and_then(|s| s.to_str());
    let src_lang_suffix = sanitize_lang_suffix(Some(&classification.source_language_code));
    let primary_content = build_file_content(
        entries,
        effective_start,
        if classification.is_foreign {
            MinutesHeaderRole::Source
        } else {
            MinutesHeaderRole::KoreanOnly
        },
        if classification.is_foreign {
            &src_lang_suffix
        } else {
            "ko"
        },
        pair_for_primary,
        false,
    );

    let secondary_content = secondary_path.map(|_| {
        let pair_for_secondary = primary_path.file_name().and_then(|s| s.to_str());
        build_file_content(
            entries,
            effective_start,
            MinutesHeaderRole::Target,
            &sanitize_lang_suffix(Some(&classification.target_language_code)),
            pair_for_secondary,
            true,
        )
    });

    let primary_tmp = temp_sibling(primary_path, "tmp");
    let secondary_tmp = secondary_path.map(|p| temp_sibling(p, "tmp"));
    let mut primary_backup: Option<PathBuf> = None;
    let primary_existed_before = primary_path.exists();
    let mut primary_committed = false;

    let res = (|| -> std::io::Result<MinutesSaveResult> {
        write_utf8_bom_file(&primary_tmp, &primary_content)?;
        if let (Some(sec_tmp), Some(sec_body)) = (&secondary_tmp, &secondary_content) {
            write_utf8_bom_file(sec_tmp, sec_body)?;
        }

        if secondary_path.is_some() && primary_existed_before {
            let bak = temp_sibling(primary_path, "bak.tmp");
            fs::copy(primary_path, &bak)?;
            primary_backup = Some(bak);
        }

        fs::rename(&primary_tmp, primary_path)?;
        primary_committed = true;

        if let (Some(sec), Some(sec_tmp)) = (secondary_path, &secondary_tmp) {
            fs::rename(sec_tmp, sec)?;
        }

        Ok(MinutesSaveResult {
            classification: classification.clone(),
            primary_path: primary_path.to_path_buf(),
            secondary_path: secondary_path.map(Path::to_path_buf),
            entry_count: entries.len(),
        })
    })();

    if res.is_err() && primary_committed {
        if primary_existed_before {
            if let Some(bak) = &primary_backup {
                let _ = fs::rename(bak, primary_path);
            }
        } else {
            let _ = fs::remove_file(primary_path);
        }
    }

    let _ = fs::remove_file(&primary_tmp);
    if let Some(sec_tmp) = &secondary_tmp {
        let _ = fs::remove_file(sec_tmp);
    }
    if let Some(bak) = &primary_backup {
        let _ = fs::remove_file(bak);
    }

    res
}

fn temp_sibling(target: &Path, ext: &str) -> PathBuf {
    let base = target
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("minutes.txt");
    target.with_file_name(format!("{base}.{}.{ext}", uuid::Uuid::new_v4().simple()))
}

fn write_utf8_bom_file(path: &Path, content: &str) -> std::io::Result<()> {
    let mut bytes = Vec::with_capacity(3 + content.len());
    bytes.extend_from_slice(&[0xEF, 0xBB, 0xBF]);
    bytes.extend_from_slice(content.as_bytes());
    fs::write(path, bytes)
}

fn resolve_session_start(
    entries: &[MinutesEntry],
    explicit: Option<DateTime<Utc>>,
) -> DateTime<Utc> {
    if let Some(ts) = explicit {
        return ts;
    }
    entries
        .first()
        .and_then(|e| e.timestamp)
        .unwrap_or_else(Utc::now)
}

fn build_file_content(
    entries: &[MinutesEntry],
    session_start: DateTime<Utc>,
    role: MinutesHeaderRole,
    language_code: &str,
    pair_file_name: Option<&str>,
    use_target_column: bool,
) -> String {
    let mut out = String::new();
    let start_str = session_start
        .with_timezone(&Local)
        .format("%Y-%m-%d %H:%M:%S")
        .to_string();
    let kind_label = match role {
        MinutesHeaderRole::Source => format!("원문 ({language_code})"),
        MinutesHeaderRole::Target => format!("번역 ({language_code})"),
        _ => format!("한국어 단독 ({language_code})"),
    };

    out.push_str("# Auto Language Interpreter (ALI) | 시작: ");
    out.push_str(&start_str);
    out.push_str(" | 구분: ");
    out.push_str(&kind_label);
    if let Some(pair_name) = pair_file_name.filter(|s| !s.is_empty()) {
        if let Some(file_only) = Path::new(pair_name).file_name().and_then(|s| s.to_str()) {
            out.push_str(" | 짝: ");
            out.push_str(file_only);
        }
    }
    out.push_str("\r\n");

    for (i, entry) in entries.iter().enumerate() {
        let sync_key = if entry.sync_key > 0 {
            entry.sync_key
        } else {
            i + 1
        };
        let ts = entry
            .timestamp
            .unwrap_or(session_start)
            .with_timezone(&Local)
            .format("%Y-%m-%d %H:%M:%S")
            .to_string();

        let raw_text = if use_target_column {
            entry
                .target_text
                .as_deref()
                .filter(|t| !t.trim().is_empty())
                .unwrap_or(MISSING_TRANSLATION_MARKER)
        } else {
            entry.source_text.as_str()
        };

        let normalized = raw_text.replace("\r\n", "\n").replace('\r', "\n");
        let mut lines = normalized.split('\n');
        let first_line = lines.next().unwrap_or("");
        out.push_str(&format!("[{sync_key:04}] [{ts}] {first_line}\r\n"));
        for cont in lines {
            out.push_str(CONTINUATION_PREFIX);
            out.push_str(cont);
            out.push_str("\r\n");
        }
    }

    out
}

fn ensure_within_size_limit(path: &Path) -> Result<(), String> {
    let meta = fs::metadata(path).map_err(|_| UNREADABLE_FORMAT_MESSAGE.to_string())?;
    if !meta.is_file() {
        return Err(UNREADABLE_FORMAT_MESSAGE.to_string());
    }
    if meta.len() > MAX_FILE_SIZE_BYTES {
        return Err("회의록 파일 크기가 50MB 상한을 초과하여 열 수 없습니다.".to_string());
    }
    Ok(())
}

pub fn try_load(path: &Path) -> Result<MinutesLoadResult, String> {
    ensure_within_size_limit(path)?;
    let pair = find_pair(path).map_err(|_| UNREADABLE_FORMAT_MESSAGE.to_string())?;
    ensure_within_size_limit(&pair.left_path)?;
    if let Some(right) = &pair.right_path {
        ensure_within_size_limit(right)?;
    }

    let left_header = MinutesHeader::try_read_from_file(&pair.left_path);
    let left_lines = parse_file_lines(&pair.left_path, left_header.as_ref().and_then(|h| h.started_at))
        .map_err(|_| UNREADABLE_FORMAT_MESSAGE.to_string())?;

    if pair.load_kind == MinutesLoadKind::Paired {
        if let Some(right_path) = &pair.right_path {
            let right_header = MinutesHeader::try_read_from_file(right_path);
            let fallback_start = right_header
                .as_ref()
                .and_then(|h| h.started_at)
                .or_else(|| left_header.as_ref().and_then(|h| h.started_at));
            let right_lines = parse_file_lines(right_path, fallback_start)
                .map_err(|_| UNREADABLE_FORMAT_MESSAGE.to_string())?;

            if left_lines.is_empty() && right_lines.is_empty() {
                return Err(UNREADABLE_FORMAT_MESSAGE.to_string());
            }

            let segments = align_pair(
                &left_lines,
                &right_lines,
                Some(&pair.source_language_code),
            )?;
            let classification = MinutesLanguageClassification {
                is_foreign: true,
                source_language_code: pair.source_language_code,
                target_language_code: pair.target_language_code,
            };
            return Ok(MinutesLoadResult {
                classification,
                segments,
                primary_path: pair.left_path,
                secondary_path: Some(right_path.clone()),
            });
        }
    }

    if left_lines.is_empty() {
        return Err(UNREADABLE_FORMAT_MESSAGE.to_string());
    }

    if pair.load_kind == MinutesLoadKind::KoreanOnly {
        let segments = build_standalone_segments(&left_lines, Some("ko"));
        return Ok(MinutesLoadResult {
            classification: MinutesLanguageClassification {
                is_foreign: false,
                source_language_code: "ko".to_string(),
                target_language_code: "ko".to_string(),
            },
            segments,
            primary_path: pair.left_path,
            secondary_path: None,
        });
    }

    let hint_lang = left_header
        .as_ref()
        .and_then(|h| h.language_code.as_deref())
        .filter(|s| !s.is_empty());
    let standalone_segments = build_standalone_segments(&left_lines, hint_lang);
    let rows_for_classify: Vec<CaptionRow> = standalone_segments
        .iter()
        .cloned()
        .map(CaptionRow::from_segment)
        .collect();
    let inferred = if left_header.as_ref().map(|h| h.role) == Some(MinutesHeaderRole::Source) {
        classify_minutes_language(Some(&pair.source_language_code), Some("ko"), &rows_for_classify)
    } else {
        classify_minutes_language(Some(""), Some("ko"), &rows_for_classify)
    };

    Ok(MinutesLoadResult {
        classification: inferred,
        segments: standalone_segments,
        primary_path: pair.left_path,
        secondary_path: None,
    })
}

fn parse_file_lines(path: &Path, header_start: Option<DateTime<Utc>>) -> std::io::Result<Vec<MinutesLine>> {
    let file = File::open(path)?;
    let reader = BufReader::new(file);
    let mut lines_iter = reader.lines();
    let mut content = String::new();
    let mut first = true;
    while let Some(line_res) = lines_iter.next() {
        let line = line_res?;
        if !first {
            content.push('\n');
        }
        if first {
            content.push_str(line.trim_start_matches('\u{FEFF}'));
            first = false;
        } else {
            content.push_str(&line);
        }
    }
    Ok(parse_lines(&content, header_start))
}

pub fn parse_lines(content: &str, default_start: Option<DateTime<Utc>>) -> Vec<MinutesLine> {
    let content = content.trim_start_matches('\u{FEFF}');
    let mut results = Vec::new();
    let mut current_date: NaiveDate = default_start
        .map(|d| d.with_timezone(&Local).date_naive())
        .unwrap_or_else(|| Local::now().date_naive());
    let mut prev_time_only_local: Option<NaiveDateTime> = None;

    let mut current_sync_key: Option<usize> = None;
    let mut current_ts: Option<DateTime<Utc>> = None;
    let mut current_text: Option<String> = None;

    let flush = |results: &mut Vec<MinutesLine>,
                 sync_key: &mut Option<usize>,
                 ts: &mut Option<DateTime<Utc>>,
                 text: &mut Option<String>| {
        if let (Some(t), Some(body)) = (*ts, text.take()) {
            results.push(MinutesLine {
                sync_key: sync_key.take(),
                timestamp: t,
                text: body,
            });
            *ts = None;
        }
    };

    for raw_line in content.lines() {
        let line = raw_line.trim_end_matches('\r');
        if let Some(buf) = current_text.as_mut() {
            if let Some(cont) = line.strip_prefix(CONTINUATION_PREFIX) {
                buf.push('\n');
                buf.push_str(cont);
                continue;
            }
        }

        if line.is_empty() || line.starts_with('#') {
            flush(
                &mut results,
                &mut current_sync_key,
                &mut current_ts,
                &mut current_text,
            );
            continue;
        }

        if let Some((sync_key, ts, text)) =
            try_match_entry_line(line, &mut current_date, &mut prev_time_only_local)
        {
            flush(
                &mut results,
                &mut current_sync_key,
                &mut current_ts,
                &mut current_text,
            );
            current_sync_key = sync_key;
            current_ts = Some(ts);
            current_text = Some(text);
        } else {
            flush(
                &mut results,
                &mut current_sync_key,
                &mut current_ts,
                &mut current_text,
            );
        }
    }

    flush(
        &mut results,
        &mut current_sync_key,
        &mut current_ts,
        &mut current_text,
    );
    results
}

fn try_match_entry_line(
    line: &str,
    current_date: &mut NaiveDate,
    prev_time_only_local: &mut Option<NaiveDateTime>,
) -> Option<(Option<usize>, DateTime<Utc>, String)> {
    static RE_INDEXED_DT: OnceLock<Regex> = OnceLock::new();
    static RE_INDEXED_T: OnceLock<Regex> = OnceLock::new();
    static RE_DT: OnceLock<Regex> = OnceLock::new();
    static RE_T: OnceLock<Regex> = OnceLock::new();

    let re1 = RE_INDEXED_DT.get_or_init(|| {
        Regex::new(r"^\[(\d+)\]\s+\[(\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2})\]\s?(.*)$")
            .expect("valid regex")
    });
    if let Some(caps) = re1.captures(line) {
        if let (Ok(key), Ok(dt)) = (
            caps[1].parse::<usize>(),
            NaiveDateTime::parse_from_str(&caps[2], "%Y-%m-%d %H:%M:%S"),
        ) {
            *current_date = dt.date();
            return Some((Some(key), local_naive_to_utc(dt), caps[3].to_string()));
        }
    }

    let re2 = RE_INDEXED_T.get_or_init(|| {
        Regex::new(r"^\[(\d+)\]\s+\[(\d{2}:\d{2}:\d{2})\]\s?(.*)$").expect("valid regex")
    });
    if let Some(caps) = re2.captures(line) {
        if let (Ok(key), Ok(tod)) = (
            caps[1].parse::<usize>(),
            NaiveTime::parse_from_str(&caps[2], "%H:%M:%S"),
        ) {
            let dt = advance_monotonic_time_only(tod, current_date, prev_time_only_local);
            return Some((Some(key), local_naive_to_utc(dt), caps[3].to_string()));
        }
    }

    let re3 = RE_DT.get_or_init(|| {
        Regex::new(r"^\[(\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2})\]\s?(.*)$").expect("valid regex")
    });
    if let Some(caps) = re3.captures(line) {
        if let Ok(dt) = NaiveDateTime::parse_from_str(&caps[1], "%Y-%m-%d %H:%M:%S") {
            *current_date = dt.date();
            return Some((None, local_naive_to_utc(dt), caps[2].to_string()));
        }
    }

    let re4 = RE_T.get_or_init(|| Regex::new(r"^\[(\d{2}:\d{2}:\d{2})\]\s?(.*)$").expect("valid regex"));
    if let Some(caps) = re4.captures(line) {
        if let Ok(tod) = NaiveTime::parse_from_str(&caps[1], "%H:%M:%S") {
            let dt = advance_monotonic_time_only(tod, current_date, prev_time_only_local);
            return Some((None, local_naive_to_utc(dt), caps[2].to_string()));
        }
    }

    None
}

fn advance_monotonic_time_only(
    tod: NaiveTime,
    current_date: &mut NaiveDate,
    prev_time_only_local: &mut Option<NaiveDateTime>,
) -> NaiveDateTime {
    let mut candidate = current_date.and_time(tod);
    if let Some(prev) = *prev_time_only_local {
        if candidate < prev {
            *current_date = current_date.succ_opt().unwrap_or(*current_date);
            candidate = current_date.and_time(tod);
        }
    }
    *prev_time_only_local = Some(candidate);
    candidate
}

fn build_standalone_segments(lines: &[MinutesLine], source_lang: Option<&str>) -> Vec<CaptionSegment> {
    lines
        .iter()
        .enumerate()
        .map(|(i, line)| {
            let text = if line.text == MISSING_TRANSLATION_MARKER {
                String::new()
            } else {
                line.text.clone()
            };
            CaptionSegment {
                sentence_id: format!("M-{:04}", i + 1),
                source_text: text,
                source_state: CaptionState::Final,
                updated_at: line.timestamp,
                target_text: None,
                translation_state: TranslationState::NotProvided,
                source_language: source_lang.map(str::to_string),
                engine_name: None,
                audio_start: None,
                audio_end: None,
            }
        })
        .collect()
}

fn normalize_target_text(text: &str) -> Option<String> {
    if text == MISSING_TRANSLATION_MARKER {
        None
    } else {
        Some(text.to_string())
    }
}

struct AlignedItem {
    timestamp: DateTime<Utc>,
    left_index: usize,
    right_index: usize,
    source_text: String,
    target_text: Option<String>,
}

pub fn align_pair(
    left_lines: &[MinutesLine],
    right_lines: &[MinutesLine],
    source_language: Option<&str>,
) -> Result<Vec<CaptionSegment>, String> {
    if left_lines.is_empty() && right_lines.is_empty() {
        return Err(UNREADABLE_FORMAT_MESSAGE.to_string());
    }

    let mut left_used = vec![false; left_lines.len()];
    let mut right_used = vec![false; right_lines.len()];
    let mut aligned: Vec<AlignedItem> = Vec::with_capacity(left_lines.len() + right_lines.len());

    // 1차 매칭: SyncKey 큐 소비 1:1 매칭
    let mut right_queues: HashMap<usize, VecDeque<usize>> = HashMap::new();
    for (j, r) in right_lines.iter().enumerate() {
        if let Some(rk) = r.sync_key {
            right_queues.entry(rk).or_default().push_back(j);
        }
    }

    for (i, l) in left_lines.iter().enumerate() {
        if let Some(lk) = l.sync_key {
            if let Some(q) = right_queues.get_mut(&lk) {
                if let Some(j) = q.pop_front() {
                    left_used[i] = true;
                    right_used[j] = true;
                    aligned.push(AlignedItem {
                        timestamp: l.timestamp,
                        left_index: i,
                        right_index: j,
                        source_text: l.text.clone(),
                        target_text: normalize_target_text(&right_lines[j].text),
                    });
                }
            }
        }
    }

    // 2차 매칭: O(N log N) 정렬 + 투포인터 ±2초
    let mut rem_left: Vec<usize> = (0..left_lines.len()).filter(|&i| !left_used[i]).collect();
    let mut rem_right: Vec<usize> = (0..right_lines.len()).filter(|&j| !right_used[j]).collect();
    rem_left.sort_by(|&a, &b| {
        left_lines[a]
            .timestamp
            .cmp(&left_lines[b].timestamp)
            .then_with(|| a.cmp(&b))
    });
    rem_right.sort_by(|&a, &b| {
        right_lines[a]
            .timestamp
            .cmp(&right_lines[b].timestamp)
            .then_with(|| a.cmp(&b))
    });

    let max_delta = ChronoDuration::seconds(2);
    let mut li = 0usize;
    let mut ri = 0usize;
    while li < rem_left.len() && ri < rem_right.len() {
        let left_idx = rem_left[li];
        let right_idx = rem_right[ri];
        let t_l = left_lines[left_idx].timestamp;
        let t_r = right_lines[right_idx].timestamp;
        let signed_diff = t_r - t_l;

        if signed_diff < -max_delta {
            ri += 1;
            continue;
        }
        if signed_diff > max_delta {
            li += 1;
            continue;
        }

        let abs_diff = signed_diff.abs();

        if t_r > t_l && li + 1 < rem_left.len() {
            let next_left_ts = left_lines[rem_left[li + 1]].timestamp;
            let next_diff = (t_r - next_left_ts).abs();
            if next_diff < abs_diff {
                let next_left_prefers_next_right = ri + 1 < rem_right.len()
                    && (right_lines[rem_right[ri + 1]].timestamp - next_left_ts).abs() <= next_diff;
                if !next_left_prefers_next_right {
                    li += 1;
                    continue;
                }
            }
        }

        if t_l > t_r && ri + 1 < rem_right.len() {
            let next_right_ts = right_lines[rem_right[ri + 1]].timestamp;
            let next_diff = (t_l - next_right_ts).abs();
            if next_diff < abs_diff {
                let next_right_prefers_next_left = li + 1 < rem_left.len()
                    && (left_lines[rem_left[li + 1]].timestamp - next_right_ts).abs() <= next_diff;
                if !next_right_prefers_next_left {
                    ri += 1;
                    continue;
                }
            }
        }

        left_used[left_idx] = true;
        right_used[right_idx] = true;
        aligned.push(AlignedItem {
            timestamp: t_l,
            left_index: left_idx,
            right_index: right_idx,
            source_text: left_lines[left_idx].text.clone(),
            target_text: normalize_target_text(&right_lines[right_idx].text),
        });
        li += 1;
        ri += 1;
    }

    // 3차: 미소비 단독 항목 병합 및 시간/순번 정렬
    for (i, l) in left_lines.iter().enumerate() {
        if !left_used[i] {
            aligned.push(AlignedItem {
                timestamp: l.timestamp,
                left_index: i,
                right_index: usize::MAX,
                source_text: l.text.clone(),
                target_text: None,
            });
        }
    }
    for (j, r) in right_lines.iter().enumerate() {
        if !right_used[j] {
            aligned.push(AlignedItem {
                timestamp: r.timestamp,
                left_index: usize::MAX,
                right_index: j,
                source_text: String::new(),
                target_text: normalize_target_text(&r.text),
            });
        }
    }

    aligned.sort_by(|a, b| {
        a.timestamp
            .cmp(&b.timestamp)
            .then_with(|| a.left_index.cmp(&b.left_index))
            .then_with(|| a.right_index.cmp(&b.right_index))
    });

    Ok(aligned
        .into_iter()
        .enumerate()
        .map(|(i, item)| CaptionSegment {
            sentence_id: format!("M-{:04}", i + 1),
            source_text: item.source_text,
            source_state: CaptionState::Final,
            updated_at: item.timestamp,
            translation_state: if item.target_text.is_none() {
                TranslationState::NotProvided
            } else {
                TranslationState::Final
            },
            target_text: item.target_text,
            source_language: source_language.map(str::to_string),
            engine_name: None,
            audio_start: None,
            audio_end: None,
        })
        .collect())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn four_timestamp_regexes_midnight_rollover_and_multiline_continuation() {
        let txt = concat!(
            "\u{FEFF}# Auto Language Interpreter (ALI) | 시작: 2026-05-01 23:59:50 | 구분: 한국어 단독 (ko)\n",
            "[0001] [2026-05-01 23:59:50] 첫째 줄\n",
            "  | 이어지는 줄\n",
            "[0002] [23:59:55] 둘째 줄\n",
            "[23:59:59] 셋째 줄\n",
            "[00:00:05] 자정 지난 줄\n",
            "[0004] [00:01:10] 인덱스 시간만\n",
        );

        let lines = parse_lines(txt, None);
        assert_eq!(lines.len(), 5);
        assert_eq!(lines[0].sync_key, Some(1));
        assert_eq!(lines[0].text, "첫째 줄\n이어지는 줄");
        assert_eq!(lines[1].sync_key, Some(2));
        assert_eq!(lines[2].sync_key, None);
        assert_eq!(lines[3].sync_key, None);
        assert_eq!(lines[4].sync_key, Some(4));

        // 자정 롤오버 검증: 23:59:59 -> 00:00:05는 다음 날이어야 함
        assert!(lines[3].timestamp > lines[2].timestamp);
        assert_eq!(
            lines[3]
                .timestamp
                .with_timezone(&Local)
                .date_naive(),
            NaiveDate::from_ymd_opt(2026, 5, 2).unwrap()
        );
    }

    #[test]
    fn header_scan_4kib_and_path_traversal_block() {
        let base_dir = std::env::temp_dir().join(format!("ali_min_test_{}", uuid::Uuid::new_v4()));
        let sub_dir = base_dir.join("sub");
        let outside_dir = base_dir.join("outside");
        fs::create_dir_all(&sub_dir).unwrap();
        fs::create_dir_all(&outside_dir).unwrap();

        let evil_outside = outside_dir.join("secret_ko.txt");
        fs::write(
            &evil_outside,
            "\u{FEFF}# Auto Language Interpreter (ALI) | 시작: 2026-05-01 10:00:00 | 구분: 번역 (ko)\n[0001] [2026-05-01 10:00:00] SECRET\n",
        )
        .unwrap();

        // 헤더 짝 필드에 상위 경로 탈출 시도(..)가 있어도 절대 로드하지 않아야 한다.
        let src_file = sub_dir.join("meeting_en.txt");
        fs::write(
            &src_file,
            "\u{FEFF}# Auto Language Interpreter (ALI) | 시작: 2026-05-01 10:00:00 | 구분: 원문 (en) | 짝: ..\\outside\\secret_ko.txt\n[0001] [2026-05-01 10:00:00] Hello\n",
        )
        .unwrap();

        let loaded = try_load(&src_file).unwrap();
        assert!(loaded.secondary_path.is_none());
        assert_eq!(loaded.segments.len(), 1);
        assert_eq!(loaded.segments[0].target_text, None);

        // 4 KiB 이후의 헤더는 무시되어야 한다
        let long_pad_file = sub_dir.join("padded.txt");
        let mut padded = vec![b' '; MAX_HEADER_SCAN_BYTES + 100];
        padded[..1].copy_from_slice(b"\n");
        let mut body = padded;
        body.extend_from_slice(
            "# Auto Language Interpreter (ALI) | 시작: 2026-05-01 10:00:00 | 구분: 원문 (en)\n"
                .as_bytes(),
        );
        fs::write(&long_pad_file, body).unwrap();
        assert!(MinutesHeader::try_read_from_file(&long_pad_file).is_none());

        let _ = fs::remove_dir_all(&base_dir);
    }

    #[test]
    fn save_roundtrip_bom_and_align_pair() {
        let dir = std::env::temp_dir().join(format!("ali_pair_test_{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&dir).unwrap();

        let cls = MinutesLanguageClassification {
            is_foreign: true,
            source_language_code: "en".to_string(),
            target_language_code: "ko".to_string(),
        };
        let now = Utc::now();
        let entries = vec![
            MinutesEntry {
                sync_key: 1,
                timestamp: Some(now),
                source_text: "Hello\nworld".to_string(),
                target_text: Some("안녕\n세계".to_string()),
            },
            MinutesEntry {
                sync_key: 2,
                timestamp: Some(now + ChronoDuration::seconds(1)),
                source_text: "Untranslated".to_string(),
                target_text: None,
            },
        ];

        let primary = dir.join("test_en.txt");
        let secondary = dir.join("test_ko.txt");
        save_to_paths(&primary, Some(&secondary), &cls, &entries, Some(now)).unwrap();

        // UTF-8 BOM 확인
        let raw_bytes = fs::read(&primary).unwrap();
        assert!(raw_bytes.starts_with(&[0xEF, 0xBB, 0xBF]));
        let ko_text = fs::read_to_string(&secondary).unwrap();
        assert!(ko_text.contains(MISSING_TRANSLATION_MARKER));

        let loaded = try_load(&primary).unwrap();
        assert_eq!(loaded.segments.len(), 2);
        assert_eq!(loaded.segments[0].source_text, "Hello\nworld");
        assert_eq!(loaded.segments[0].target_text.as_deref(), Some("안녕\n세계"));
        assert_eq!(loaded.segments[1].target_text, None);
        assert_eq!(loaded.segments[1].translation_state, TranslationState::NotProvided);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn align_pair_matches_sync_key_two_pointer_2s_and_solo_entries() {
        let base = Utc::now();
        let left = vec![
            MinutesLine {
                sync_key: Some(1),
                timestamp: base,
                text: "SyncKey match".into(),
            },
            MinutesLine {
                sync_key: None,
                timestamp: base + ChronoDuration::seconds(5),
                text: "Time match".into(),
            },
            MinutesLine {
                sync_key: None,
                timestamp: base + ChronoDuration::seconds(20),
                text: "Left solo".into(),
            },
        ];
        let right = vec![
            MinutesLine {
                sync_key: Some(1),
                timestamp: base + ChronoDuration::seconds(10),
                text: "싱크키 일치".into(),
            },
            MinutesLine {
                sync_key: None,
                timestamp: base + ChronoDuration::seconds(6),
                text: "±2초 일치".into(),
            },
            MinutesLine {
                sync_key: None,
                timestamp: base + ChronoDuration::seconds(30),
                text: "오른쪽 단독".into(),
            },
        ];
        let segs = align_pair(&left, &right, Some("en")).unwrap();
        assert_eq!(segs.len(), 4);
        assert_eq!(segs[0].source_text, "SyncKey match");
        assert_eq!(segs[0].target_text.as_deref(), Some("싱크키 일치"));
        assert_eq!(segs[1].source_text, "Time match");
        assert_eq!(segs[1].target_text.as_deref(), Some("±2초 일치"));
        assert_eq!(segs[2].source_text, "Left solo");
        assert_eq!(segs[2].target_text, None);
        assert_eq!(segs[3].source_text, "");
        assert_eq!(segs[3].target_text.as_deref(), Some("오른쪽 단독"));
    }
}
