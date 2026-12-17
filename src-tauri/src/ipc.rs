use serde::{Deserialize, Deserializer, Serialize};

use crate::glossary::GlossaryEntry;

/// 출력 모드: 스피커만 / 자막만(기본, 하울링 방지) / 둘 다.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize, Default)]
pub enum OutputMode {
    SpeakerOnly,
    #[default]
    CaptionOnly,
    Both,
}

/// 원문 자막 인식 상태.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum CaptionState {
    Partial,
    Final,
    Interrupted,
}

/// 번역 자막 상태.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum TranslationState {
    NotProvided,
    Pending,
    Partial,
    Final,
    Interrupted,
}

/// 엔진 수명주기 상태.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize, Default)]
pub enum EngineStatus {
    #[default]
    Stopped,
    Connecting,
    Running,
    Reconnecting,
    Faulted,
}

/// JSON에서 누락된 필드(None)와 명시적 null(Some(None))을 구분하는 역직렬화 도우미.
pub fn deserialize_optional_nullable<'de, D>(
    deserializer: D,
) -> Result<Option<Option<String>>, D::Error>
where
    D: Deserializer<'de>,
{
    Ok(Some(Option::<String>::deserialize(deserializer)?))
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsDto {
    pub capture_device_id: Option<String>,
    pub render_device_id: Option<String>,
    pub output_mode: OutputMode,
    pub engine_id: String,
    pub caption_font_size: f64,
    pub caption_bar_height: f64,
    pub caption_bar_font_size: f64,
    pub always_on_top_bar: bool,
    pub source_language_hint: String,
    pub target_language: String,
    pub soniox_model: String,
    pub minutes_folder_path: Option<String>,
    pub auto_record: bool,
    pub remote_server_url: String,
    pub glossary_entries: Vec<GlossaryEntry>,
    pub glossary_hints: Vec<String>,
}

#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsPatchDto {
    #[serde(default, deserialize_with = "deserialize_optional_nullable")]
    pub capture_device_id: Option<Option<String>>,
    #[serde(default, deserialize_with = "deserialize_optional_nullable")]
    pub render_device_id: Option<Option<String>>,
    pub output_mode: Option<OutputMode>,
    pub engine_id: Option<String>,
    pub caption_font_size: Option<f64>,
    pub caption_bar_height: Option<f64>,
    pub caption_bar_font_size: Option<f64>,
    pub always_on_top_bar: Option<bool>,
    pub source_language_hint: Option<String>,
    pub target_language: Option<String>,
    pub soniox_model: Option<String>,
    #[serde(default, deserialize_with = "deserialize_optional_nullable")]
    pub minutes_folder_path: Option<Option<String>>,
    pub auto_record: Option<bool>,
    pub remote_server_url: Option<String>,
    pub glossary_entries: Option<Vec<GlossaryEntry>>,
    pub glossary_hints: Option<Vec<String>>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct EngineOptionDto {
    pub id: String,
    pub display_name: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AudioDeviceDto {
    pub id: String,
    pub name: String,
    pub is_default: bool,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AudioDevicesDto {
    pub capture: Vec<AudioDeviceDto>,
    pub render: Vec<AudioDeviceDto>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SecretStatusDto {
    pub has_soniox_key: bool,
    pub has_remote_token: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CablePromptDto {
    pub kind: String,
    pub cable_name: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CaptionRowDto {
    pub sentence_id: String,
    pub source_text: String,
    pub source_state: CaptionState,
    pub target_text: Option<String>,
    pub translation_state: TranslationState,
    pub source_language: Option<String>,
    pub engine_name: Option<String>,
    pub timestamp: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BootstrapDto {
    pub settings: SettingsDto,
    pub engines: Vec<EngineOptionDto>,
    pub devices: AudioDevicesDto,
    pub secrets: SecretStatusDto,
    pub resolved_minutes_dir: String,
    pub cable_prompt: CablePromptDto,
    pub initial_notices: Vec<String>,
    pub rows: Vec<CaptionRowDto>,
    pub is_running: bool,
    pub is_viewing_loaded_minutes: bool,
    pub transmit_status_text: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ActionResultDto {
    pub ok: bool,
    pub notice: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub settings: Option<SettingsDto>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub resolved_minutes_dir: Option<String>,
}

impl ActionResultDto {
    pub fn ok_with_notice(notice: impl Into<String>) -> Self {
        Self {
            ok: true,
            notice: Some(notice.into()),
            settings: None,
            resolved_minutes_dir: None,
        }
    }

    pub fn ok_quiet() -> Self {
        Self {
            ok: true,
            notice: None,
            settings: None,
            resolved_minutes_dir: None,
        }
    }

    pub fn err(notice: impl Into<String>) -> Self {
        Self {
            ok: false,
            notice: Some(notice.into()),
            settings: None,
            resolved_minutes_dir: None,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TelemetryDto {
    pub running: bool,
    pub mode: OutputMode,
    pub capture_active: bool,
    pub playback_active: bool,
    pub engine_active: bool,
    pub input_peak: f32,
    pub capture_name: Option<String>,
    pub render_name: Option<String>,
    pub engine_id: Option<String>,
    pub engine_name: Option<String>,
    pub engine_status: EngineStatus,
    pub sent_bytes: u64,
    pub dropped_chunks: u64,
    pub playback_overflows: u64,
    pub queue_length: usize,
    pub queue_capacity: usize,
    pub last_final_latency_ms: Option<i64>,
    pub transmit_status_text: String,
    pub recording: bool,
    pub recording_elapsed_sec: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CaptionUpsertEventDto {
    pub revision: u64,
    pub rows: Vec<CaptionRowDto>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CaptionResetEventDto {
    pub revision: u64,
    pub rows: Vec<CaptionRowDto>,
    pub is_viewing_loaded_minutes: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ManualSaveCheckDto {
    pub has_content: bool,
    pub selected_path: Option<String>,
    pub primary_path: Option<String>,
    pub secondary_path: Option<String>,
    pub existing_paths: Vec<String>,
    pub notice: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SessionNoticeEventDto {
    pub message: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsUpdatedEventDto {
    pub settings: SettingsDto,
    pub resolved_minutes_dir: String,
    pub transmit_status_text: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CaptionBarModeEventDto {
    pub active: bool,
}
