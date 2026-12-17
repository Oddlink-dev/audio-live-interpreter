use std::collections::BTreeMap;
use std::fs;
use std::path::{Path, PathBuf};

use serde::{Deserialize, Deserializer, Serialize};
use serde_json::Value;

use crate::engines::EngineIds;
use crate::glossary::{sanitize_glossary_entries, sanitize_glossary_hints, GlossaryEntry};
use crate::ipc::{OutputMode, SettingsDto, SettingsPatchDto};
use crate::validation::{
    clamp_bar_height, clamp_font_size, try_normalize_directory_path, try_normalize_language_hint,
    try_normalize_model_name, try_normalize_target_language, try_normalize_websocket_url,
    DEFAULT_BAR_HEIGHT, DEFAULT_REMOTE_SERVER_URL, DEFAULT_SONIOX_MODEL,
};

fn default_true() -> bool {
    true
}

fn deserialize_null_default<'de, D, T>(deserializer: D) -> Result<T, D::Error>
where
    T: Default + Deserialize<'de>,
    D: Deserializer<'de>,
{
    Ok(Option::<T>::deserialize(deserializer)?.unwrap_or_default())
}

/// `%AppData%\ALI\settings.json` 디스크 포맷(기존 WPF PascalCase 100% 호환).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct AppSettings {
    #[serde(rename = "CaptureDeviceId", alias = "captureDeviceId")]
    pub capture_device_id: Option<String>,
    #[serde(rename = "RenderDeviceId", alias = "renderDeviceId")]
    pub render_device_id: Option<String>,
    #[serde(rename = "OutputMode", alias = "outputMode")]
    pub output_mode: OutputMode,
    #[serde(rename = "EngineId", alias = "engineId")]
    pub engine_id: String,
    #[serde(rename = "CaptionFontSize", alias = "captionFontSize")]
    pub caption_font_size: f64,
    #[serde(rename = "CaptionBarHeight", alias = "captionBarHeight")]
    pub caption_bar_height: f64,
    #[serde(rename = "CaptionBarFontSize", alias = "captionBarFontSize")]
    pub caption_bar_font_size: f64,
    #[serde(rename = "AlwaysOnTopBar", alias = "alwaysOnTopBar")]
    pub always_on_top_bar: bool,
    #[serde(rename = "SourceLanguageHint", alias = "sourceLanguageHint")]
    pub source_language_hint: String,
    #[serde(rename = "TargetLanguage", alias = "targetLanguage")]
    pub target_language: String,
    #[serde(rename = "SonioxModel", alias = "sonioxModel")]
    pub soniox_model: String,
    #[serde(rename = "MinutesFolderPath", alias = "minutesFolderPath")]
    pub minutes_folder_path: Option<String>,
    #[serde(rename = "AutoRecord", alias = "autoRecord", default = "default_true")]
    pub auto_record: bool,
    #[serde(rename = "RemoteServerUrl", alias = "remoteServerUrl")]
    pub remote_server_url: String,
    #[serde(
        rename = "GlossaryEntries",
        alias = "glossaryEntries",
        default,
        deserialize_with = "deserialize_null_default"
    )]
    pub glossary_entries: Vec<GlossaryEntry>,
    #[serde(
        rename = "GlossaryHints",
        alias = "glossaryHints",
        default,
        deserialize_with = "deserialize_null_default"
    )]
    pub glossary_hints: Vec<String>,
    /// `WhisperModelPath` 등 기존 WPF/미지 필드를 라운드트립에서 유실 없이 보존한다.
    #[serde(flatten)]
    pub extra: BTreeMap<String, Value>,
}

impl Default for AppSettings {
    fn default() -> Self {
        Self {
            capture_device_id: None,
            render_device_id: None,
            output_mode: OutputMode::CaptionOnly,
            engine_id: EngineIds::FAKE.to_string(),
            caption_font_size: 18.0,
            caption_bar_height: DEFAULT_BAR_HEIGHT,
            caption_bar_font_size: 18.0,
            always_on_top_bar: true,
            source_language_hint: "en".to_string(),
            target_language: "ko".to_string(),
            soniox_model: DEFAULT_SONIOX_MODEL.to_string(),
            minutes_folder_path: None,
            auto_record: true,
            remote_server_url: DEFAULT_REMOTE_SERVER_URL.to_string(),
            glossary_entries: Vec::new(),
            glossary_hints: Vec::new(),
            extra: BTreeMap::new(),
        }
    }
}

impl AppSettings {
    pub fn to_dto(&self) -> SettingsDto {
        SettingsDto {
            capture_device_id: self.capture_device_id.clone(),
            render_device_id: self.render_device_id.clone(),
            output_mode: self.output_mode,
            engine_id: self.engine_id.clone(),
            caption_font_size: self.caption_font_size,
            caption_bar_height: self.caption_bar_height,
            caption_bar_font_size: self.caption_bar_font_size,
            always_on_top_bar: self.always_on_top_bar,
            source_language_hint: self.source_language_hint.clone(),
            target_language: self.target_language.clone(),
            soniox_model: self.soniox_model.clone(),
            minutes_folder_path: self.minutes_folder_path.clone(),
            auto_record: self.auto_record,
            remote_server_url: self.remote_server_url.clone(),
            glossary_entries: self.glossary_entries.clone(),
            glossary_hints: self.glossary_hints.clone(),
        }
    }
}

/// `%AppData%\ALI` 디렉터리를 반환한다.
pub fn app_data_ali_dir() -> PathBuf {
    #[cfg(windows)]
    if let Some(roaming) = get_roaming_appdata_win32() {
        return roaming.join("ALI");
    }
    let base = std::env::var_os("APPDATA")
        .map(PathBuf::from)
        .unwrap_or_else(|| std::env::temp_dir());
    base.join("ALI")
}

#[cfg(windows)]
fn get_roaming_appdata_win32() -> Option<PathBuf> {
    use windows::Win32::System::Com::CoTaskMemFree;
    use windows::Win32::UI::Shell::{FOLDERID_RoamingAppData, SHGetKnownFolderPath, KF_FLAG_DEFAULT};

    unsafe {
        let ptr = SHGetKnownFolderPath(&FOLDERID_RoamingAppData, KF_FLAG_DEFAULT, None)
            .ok()?;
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

pub struct SettingsStore {
    file_path: PathBuf,
}

#[derive(Debug, Clone)]
pub struct LoadedSettingsState {
    pub settings: AppSettings,
    /// 디스크에 저장되어 있던 원본 EngineId (`whisper`, `compare` 등 레거시 값 포함).
    pub persisted_engine_id: String,
    /// 부팅 시 파일 읽기/JSON 파싱 실패로 기본값 폴백한 경우 true. 명시적 변경 전 덮어쓰기 방지.
    pub defer_save: bool,
    /// 레거시 미지원 엔진 ID에서 `"fake"`로 폴백되었는지 여부.
    pub legacy_engine_fallback: Option<String>,
}

impl SettingsStore {
    pub fn default_path() -> PathBuf {
        app_data_ali_dir().join("settings.json")
    }

    pub fn new(file_path: PathBuf) -> Self {
        Self { file_path }
    }

    pub fn path(&self) -> &Path {
        &self.file_path
    }

    /// 파일 없음/손상 시 예외 없이 기본값을 반환하고 손상 시 `defer_save = true`로 보호한다.
    pub fn load(&self) -> LoadedSettingsState {
        if !self.file_path.exists() {
            let defaults = AppSettings::default();
            return LoadedSettingsState {
                persisted_engine_id: defaults.engine_id.clone(),
                settings: defaults,
                defer_save: false,
                legacy_engine_fallback: None,
            };
        }

        let raw = match fs::read_to_string(&self.file_path) {
            Ok(s) => s,
            Err(_) => {
                let defaults = AppSettings::default();
                return LoadedSettingsState {
                    persisted_engine_id: defaults.engine_id.clone(),
                    settings: defaults,
                    defer_save: true,
                    legacy_engine_fallback: None,
                };
            }
        };

        // UTF-8 BOM이 섞여 있어도 안전하게 파싱한다.
        let trimmed_bom = raw.trim_start_matches('\u{FEFF}');
        let mut parsed: AppSettings = match serde_json::from_str(trimmed_bom) {
            Ok(v) => v,
            Err(_) => {
                let defaults = AppSettings::default();
                return LoadedSettingsState {
                    persisted_engine_id: defaults.engine_id.clone(),
                    settings: defaults,
                    defer_save: true,
                    legacy_engine_fallback: None,
                };
            }
        };

        parsed.caption_font_size = clamp_font_size(parsed.caption_font_size);
        parsed.caption_bar_height = clamp_bar_height(parsed.caption_bar_height);
        parsed.caption_bar_font_size = clamp_font_size(parsed.caption_bar_font_size);
        parsed.glossary_entries = sanitize_glossary_entries(&parsed.glossary_entries);
        parsed.glossary_hints = sanitize_glossary_hints(&parsed.glossary_hints);

        let persisted_engine_id = parsed.engine_id.clone();
        let mut legacy_engine_fallback = None;
        if !EngineIds::is_supported(&parsed.engine_id) {
            legacy_engine_fallback = Some(parsed.engine_id.clone());
            parsed.engine_id = EngineIds::FAKE.to_string();
        }

        LoadedSettingsState {
            settings: parsed,
            persisted_engine_id,
            defer_save: false,
            legacy_engine_fallback,
        }
    }

    /// `.tmp` 임시 파일에 기록한 뒤 원자적으로 교체한다.
    /// 저장 시 디스크 `EngineId`에는 `persisted_engine_id`를 기록해 레거시 엔진 ID가 유실되지 않게 한다.
    pub fn save(
        &self,
        settings: &AppSettings,
        persisted_engine_id: &str,
    ) -> std::io::Result<()> {
        let mut to_write = settings.clone();
        to_write.engine_id = persisted_engine_id.to_string();

        if let Some(parent) = self.file_path.parent() {
            fs::create_dir_all(parent)?;
        }

        let json = serde_json::to_string_pretty(&to_write)
            .map_err(|e| std::io::Error::new(std::io::ErrorKind::InvalidData, e))?;

        let tmp_name = format!(
            "{}.{}.tmp",
            self.file_path
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or("settings.json"),
            uuid::Uuid::new_v4().simple()
        );
        let tmp_path = self.file_path.with_file_name(tmp_name);

        let write_res = (|| -> std::io::Result<()> {
            fs::write(&tmp_path, json)?;
            fs::rename(&tmp_path, &self.file_path)?;
            Ok(())
        })();

        if write_res.is_err() {
            let _ = fs::remove_file(&tmp_path);
        }
        write_res
    }
}

/// 패치 적용 전 전체 필드 검증을 수행한다. 어느 하나라도 잘못되면 기존 상태를 변경하지 않는다.
pub fn apply_settings_patch(
    current: &AppSettings,
    persisted_engine_id: &str,
    patch: &SettingsPatchDto,
) -> Result<(AppSettings, String), String> {
    let mut next = current.clone();
    let mut next_persisted_engine = persisted_engine_id.to_string();

    if let Some(cap) = &patch.capture_device_id {
        next.capture_device_id = cap.as_deref().map(str::trim).filter(|s| !s.is_empty()).map(str::to_string);
    }
    if let Some(ren) = &patch.render_device_id {
        next.render_device_id = ren.as_deref().map(str::trim).filter(|s| !s.is_empty()).map(str::to_string);
    }
    if let Some(mode) = patch.output_mode {
        next.output_mode = mode;
    }
    if let Some(engine_id) = &patch.engine_id {
        let trimmed = engine_id.trim();
        if !EngineIds::is_supported(trimmed) {
            return Err(format!("지원하지 않는 엔진입니다: {trimmed}"));
        }
        next.engine_id = trimmed.to_string();
        next_persisted_engine = trimmed.to_string();
    }
    if let Some(font_size) = patch.caption_font_size {
        next.caption_font_size = clamp_font_size(font_size);
    }
    if let Some(bar_height) = patch.caption_bar_height {
        next.caption_bar_height = clamp_bar_height(bar_height);
    }
    if let Some(bar_font_size) = patch.caption_bar_font_size {
        next.caption_bar_font_size = clamp_font_size(bar_font_size);
    }
    if let Some(pin) = patch.always_on_top_bar {
        next.always_on_top_bar = pin;
    }
    if let Some(hint) = &patch.source_language_hint {
        next.source_language_hint =
            try_normalize_language_hint(Some(hint)).map_err(str::to_string)?;
    }
    if let Some(target) = &patch.target_language {
        next.target_language =
            try_normalize_target_language(Some(target)).map_err(str::to_string)?;
    }
    if let Some(model) = &patch.soniox_model {
        next.soniox_model =
            try_normalize_model_name(Some(model)).map_err(str::to_string)?;
    }
    if let Some(folder_patch) = &patch.minutes_folder_path {
        next.minutes_folder_path =
            try_normalize_directory_path(folder_patch.as_deref()).map_err(str::to_string)?;
    }
    if let Some(auto_rec) = patch.auto_record {
        next.auto_record = auto_rec;
    }
    if let Some(url) = &patch.remote_server_url {
        next.remote_server_url =
            try_normalize_websocket_url(Some(url)).map_err(str::to_string)?;
    }
    if let Some(entries) = &patch.glossary_entries {
        next.glossary_entries = sanitize_glossary_entries(entries);
    }
    if let Some(hints) = &patch.glossary_hints {
        next.glossary_hints = sanitize_glossary_hints(hints);
    }

    Ok((next, next_persisted_engine))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn settings_preserves_wpf_pascalcase_extra_fields_and_legacy_engine_id() {
        let dir = std::env::temp_dir().join(format!("ali_settings_test_{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&dir).unwrap();
        let path = dir.join("settings.json");

        // 기존 WPF settings.json 포맷 (WhisperModelPath + 레거시 EngineId="whisper" + 미지 필드)
        let wpf_json = r#"{
  "CaptureDeviceId": "cap-1",
  "RenderDeviceId": null,
  "OutputMode": "Both",
  "EngineId": "whisper",
  "CaptionFontSize": 24,
  "WhisperModelPath": "C:\\models\\ggml-base.bin",
  "SourceLanguageHint": "ja",
  "TargetLanguage": "ko",
  "SonioxModel": "stt-rt-v6",
  "MinutesFolderPath": null,
  "RemoteServerUrl": "ws://100.92.119.24:8790/ws/transcribe",
  "CustomLegacyFlag": 42
}"#;
        fs::write(&path, wpf_json).unwrap();

        let store = SettingsStore::new(path.clone());
        let loaded = store.load();
        assert!(!loaded.defer_save);
        assert_eq!(loaded.persisted_engine_id, "whisper");
        assert_eq!(loaded.settings.engine_id, "fake"); // 런타임만 fake 폴백
        assert_eq!(loaded.legacy_engine_fallback.as_deref(), Some("whisper"));
        assert_eq!(loaded.settings.output_mode, OutputMode::Both);
        assert_eq!(loaded.settings.caption_font_size, 24.0);
        assert_eq!(
            loaded.settings.extra.get("WhisperModelPath").and_then(|v| v.as_str()),
            Some(r"C:\models\ggml-base.bin")
        );
        assert_eq!(
            loaded.settings.extra.get("CustomLegacyFlag").and_then(|v| v.as_i64()),
            Some(42)
        );

        // 글자 크기만 바꾼 저장 시 persisted_engine_id("whisper")와 extra 필드가 보존되어야 한다.
        let mut modified = loaded.settings.clone();
        modified.caption_font_size = 26.0;
        store.save(&modified, &loaded.persisted_engine_id).unwrap();

        let raw_saved = fs::read_to_string(&path).unwrap();
        let v: Value = serde_json::from_str(&raw_saved).unwrap();
        assert_eq!(v["EngineId"], "whisper");
        assert_eq!(v["WhisperModelPath"], r"C:\models\ggml-base.bin");
        assert_eq!(v["CustomLegacyFlag"], 42);
        assert_eq!(v["CaptionFontSize"], 26.0);
        assert_eq!(v["CaptionBarHeight"], 132.0);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn corrupt_settings_sets_defer_save_and_does_not_overwrite() {
        let dir = std::env::temp_dir().join(format!("ali_corrupt_test_{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&dir).unwrap();
        let path = dir.join("settings.json");
        fs::write(&path, "{ corrupt json !!!").unwrap();

        let store = SettingsStore::new(path.clone());
        let loaded = store.load();
        assert!(loaded.defer_save);
        assert_eq!(loaded.settings.output_mode, OutputMode::CaptionOnly);
        assert_eq!(fs::read_to_string(&path).unwrap(), "{ corrupt json !!!");

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn patch_distinguishes_omitted_vs_null_nullable_fields() {
        let mut base = AppSettings::default();
        base.capture_device_id = Some("cap-123".to_string());
        base.minutes_folder_path = Some(r"C:\Temp\Minutes".to_string());

        // 생략된 필드는 유지, 명시적 null만 None으로 초기화
        let patch: SettingsPatchDto =
            serde_json::from_str(r#"{"minutesFolderPath": null}"#).unwrap();
        let (next, _) = apply_settings_patch(&base, "fake", &patch).unwrap();
        assert_eq!(next.capture_device_id.as_deref(), Some("cap-123"));
        assert_eq!(next.minutes_folder_path, None);
    }

    #[test]
    fn auto_record_defaults_to_true_and_toggles_cleanly_through_patch_and_store() {
        let dir = std::env::temp_dir().join(format!("ali_autorec_test_{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&dir).unwrap();
        let path = dir.join("settings.json");

        // Legacy settings.json lacking AutoRecord defaults to true
        fs::write(&path, r#"{"OutputMode": "CaptionOnly", "EngineId": "fake"}"#).unwrap();
        let store = SettingsStore::new(path.clone());
        let loaded = store.load();
        assert!(loaded.settings.auto_record);
        assert!(loaded.settings.to_dto().auto_record);

        // Patch toggling autoRecord: false round-trips through store & DTO
        let patch: SettingsPatchDto = serde_json::from_str(r#"{"autoRecord": false}"#).unwrap();
        let (next, persisted) =
            apply_settings_patch(&loaded.settings, &loaded.persisted_engine_id, &patch).unwrap();
        assert!(!next.auto_record);
        assert!(!next.to_dto().auto_record);

        store.save(&next, &persisted).unwrap();
        let reloaded = store.load();
        assert!(!reloaded.settings.auto_record);
        assert!(!reloaded.settings.to_dto().auto_record);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn glossary_fields_default_on_missing_or_null_and_roundtrip_cleanly() {
        let dir = std::env::temp_dir().join(format!("ali_glossary_test_{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&dir).unwrap();
        let path = dir.join("settings.json");

        // 명시적 null이 있어도 손상 폴백(defer_save=true) 없이 빈 목록으로 로드되어야 한다.
        fs::write(
            &path,
            r#"{"OutputMode":"CaptionOnly","EngineId":"fake","GlossaryEntries":null,"GlossaryHints":null}"#,
        )
        .unwrap();
        let store = SettingsStore::new(path.clone());
        let loaded = store.load();
        assert!(!loaded.defer_save);
        assert!(loaded.settings.glossary_entries.is_empty());
        assert!(loaded.settings.glossary_hints.is_empty());

        // 패치 적용 -> 저장 -> 재로드 라운드트립 검증
        let patch: SettingsPatchDto = serde_json::from_str(
            r#"{"glossaryEntries":[{"wrong":"실팩스","correct":"Silfex"}],"glossaryHints":["Silfex","ALI"]}"#,
        )
        .unwrap();
        let (next, persisted) =
            apply_settings_patch(&loaded.settings, &loaded.persisted_engine_id, &patch).unwrap();
        store.save(&next, &persisted).unwrap();

        let reloaded = store.load();
        assert!(!reloaded.defer_save);
        assert_eq!(reloaded.settings.glossary_entries.len(), 1);
        assert_eq!(reloaded.settings.glossary_entries[0].wrong, "실팩스");
        assert_eq!(reloaded.settings.glossary_entries[0].correct, "Silfex");
        assert_eq!(reloaded.settings.glossary_hints, vec!["Silfex", "ALI"]);

        let _ = fs::remove_dir_all(&dir);
    }
}
