use std::collections::HashMap;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use chrono::{DateTime, Utc};
use futures_util::stream::SplitSink;
use futures_util::{SinkExt, StreamExt};
use serde_json::{json, Value};
use tokio::net::TcpStream;
use tokio::sync::{mpsc, Mutex as AsyncMutex};
use tokio::task::JoinHandle;
use tokio_tungstenite::tungstenite::client::IntoClientRequest;
use tokio_tungstenite::tungstenite::http::{HeaderValue, StatusCode};
use tokio_tungstenite::tungstenite::protocol::frame::coding::CloseCode;
use tokio_tungstenite::tungstenite::protocol::{CloseFrame, WebSocketConfig};
use tokio_tungstenite::tungstenite::{Error as WsError, Message};
use tokio_tungstenite::{connect_async_with_config, MaybeTlsStream, WebSocketStream};

use crate::audio::AudioChunk;
use crate::captions::{CaptionSegment, CaptionUpdate};
use crate::engines::{BoxFuture, CancelToken, EngineEvent, SpeechProvider};
use crate::ipc::{CaptionState, EngineStatus, TranslationState};
use crate::secrets::{SecretStore, KEY_SONIOX_API};

pub const DEFAULT_SONIOX_ENDPOINT: &str = "wss://stt-rt.soniox.com/transcribe-websocket";
pub const MAX_WS_MESSAGE_BYTES: usize = 1024 * 1024;
pub const KEEPALIVE_INTERVAL: Duration = Duration::from_secs(15);
pub const STOP_DRAIN_TIMEOUT: Duration = Duration::from_secs(3);

pub const MSG_MISSING_API_KEY: &str =
    "Soniox API 키가 설정되지 않았습니다 — [설정]에서 API 키를 입력하세요.";
pub const MSG_CONNECTING: &str = "Soniox 서버에 연결 중입니다.";
pub const MSG_INITIAL_CONNECT_FAILED: &str =
    "Soniox 서버 초기 연결에 실패했습니다 — 네트워크와 설정을 확인하세요.";
pub const MSG_RECONNECT_EXHAUSTED: &str =
    "Soniox 연결 복구에 실패했습니다 — 중지 후 다시 시도하세요.";

pub const MSG_AUTH_FAILURE: &str =
    "Soniox API 키 인증에 실패했습니다 — [설정]에서 API 키를 확인하세요.";
pub const MSG_INSUFFICIENT_CREDITS: &str =
    "Soniox 계정 크레딧 또는 할당량이 부족합니다 — 계정 상태를 확인하세요.";
pub const MSG_CONNECTION_REPLACED: &str =
    "다른 연결로 인해 Soniox 세션이 종료되었습니다.";
pub const MSG_INVALID_REQUEST: &str =
    "Soniox 요청 설정에 오류가 있습니다 — 모델과 언어 설정을 확인하세요.";
pub const MSG_MAX_DURATION: &str =
    "세션 최대 시간에 도달하여 새 Soniox 연결로 전환 중입니다.";
pub const MSG_TRANSIENT: &str = "Soniox 연결이 끊어져 재연결 중입니다.";
pub const MSG_UNKNOWN: &str = "Soniox 연결 오류가 발생하여 재연결을 시도 중입니다.";

/// 원문 힌트(비면 `"en"` 폴백)와 번역 언어(대소문자 무시 비교로 동일하면 중복 제거).
pub fn build_language_hints(source_hint: Option<&str>, target: &str) -> Vec<String> {
    let source = source_hint
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .unwrap_or("en");
    let target_trimmed = target.trim();
    if target_trimmed.is_empty() || source.eq_ignore_ascii_case(target_trimmed) {
        vec![source.to_string()]
    } else {
        vec![source.to_string(), target_trimmed.to_string()]
    }
}

#[derive(Debug, Clone)]
pub struct SonioxOptions {
    pub endpoint: String,
    pub model: String,
    pub language_hints: Vec<String>,
    pub target_language: String,
    pub context_terms: Vec<String>,
    pub enable_endpoint_detection: bool,
    pub max_endpoint_delay_ms: i32,
    pub max_reconnect_attempts: usize,
    pub initial_backoff: Duration,
    pub max_backoff: Duration,
    pub soft_split_char_limit: usize,
    pub keepalive_interval: Duration,
    pub stop_drain_timeout: Duration,
}

impl Default for SonioxOptions {
    fn default() -> Self {
        Self {
            endpoint: DEFAULT_SONIOX_ENDPOINT.to_string(),
            model: "stt-rt-v6".to_string(),
            language_hints: vec!["en".to_string(), "ko".to_string()],
            target_language: "ko".to_string(),
            context_terms: Vec::new(),
            enable_endpoint_detection: true,
            max_endpoint_delay_ms: 1000,
            max_reconnect_attempts: 5,
            initial_backoff: Duration::from_secs(1),
            max_backoff: Duration::from_secs(16),
            soft_split_char_limit: 200,
            keepalive_interval: KEEPALIVE_INTERVAL,
            stop_drain_timeout: STOP_DRAIN_TIMEOUT,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SonioxToken {
    pub text: String,
    pub is_final: bool,
    pub translation_status: String,
    pub language: Option<String>,
    pub source_language: Option<String>,
    pub start_ms: Option<i32>,
    pub end_ms: Option<i32>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SonioxServerMessage {
    pub tokens: Vec<SonioxToken>,
    pub finished: bool,
    pub error_code: Option<i32>,
    pub error_type: Option<String>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SonioxErrorKind {
    AuthFailure,
    InvalidRequest,
    MaxDurationReached,
    Transient,
    Unknown,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SonioxErrorDecision {
    pub kind: SonioxErrorKind,
    pub should_reconnect: bool,
    pub user_message: &'static str,
}

pub fn build_config_json(options: &SonioxOptions) -> String {
    let hints: Vec<&str> = options
        .language_hints
        .iter()
        .map(String::as_str)
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .collect();

    let mut obj = serde_json::Map::new();
    obj.insert("model".into(), json!(options.model));
    obj.insert("audio_format".into(), json!("pcm_s16le"));
    obj.insert("sample_rate".into(), json!(16000));
    obj.insert("num_channels".into(), json!(1));
    if !hints.is_empty() {
        obj.insert("language_hints".into(), json!(hints));
    }
    obj.insert(
        "enable_endpoint_detection".into(),
        json!(options.enable_endpoint_detection),
    );
    if options.enable_endpoint_detection {
        obj.insert(
            "max_endpoint_delay_ms".into(),
            json!(options.max_endpoint_delay_ms.clamp(500, 3000)),
        );
    }
    if !options.target_language.trim().is_empty() {
        obj.insert(
            "translation".into(),
            json!({
                "type": "one_way",
                "target_language": options.target_language.trim()
            }),
        );
    }
    let ctx_terms: Vec<&str> = options
        .context_terms
        .iter()
        .map(String::as_str)
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .take(200)
        .collect();
    if !ctx_terms.is_empty() {
        obj.insert("context".into(), json!({ "terms": ctx_terms }));
    }
    Value::Object(obj).to_string()
}

pub fn build_keepalive_json() -> &'static str {
    r#"{"keep_alive":true}"#
}

pub fn parse_server_message(raw: &str) -> Result<SonioxServerMessage, serde_json::Error> {
    if raw.trim().is_empty() {
        return Ok(SonioxServerMessage {
            tokens: Vec::new(),
            finished: false,
            error_code: None,
            error_type: None,
        });
    }
    let root: Value = serde_json::from_str(raw)?;
    let mut tokens = Vec::new();
    if let Some(arr) = root.get("tokens").and_then(|v| v.as_array()) {
        for item in arr {
            let text = item
                .get("text")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .to_string();
            let is_final = item
                .get("is_final")
                .and_then(|v| v.as_bool())
                .unwrap_or(false);
            let translation_status = item
                .get("translation_status")
                .and_then(|v| v.as_str())
                .unwrap_or("none")
                .to_string();
            let language = item
                .get("language")
                .and_then(|v| v.as_str())
                .map(str::to_string);
            let source_language = item
                .get("source_language")
                .and_then(|v| v.as_str())
                .map(str::to_string);
            let start_ms = item
                .get("start_ms")
                .and_then(|v| v.as_i64())
                .map(|n| n as i32);
            let end_ms = item
                .get("end_ms")
                .and_then(|v| v.as_i64())
                .map(|n| n as i32);
            tokens.push(SonioxToken {
                text,
                is_final,
                translation_status,
                language,
                source_language,
                start_ms,
                end_ms,
            });
        }
    }

    let finished = root
        .get("finished")
        .and_then(|v| v.as_bool())
        .unwrap_or(false);
    let error_code = root
        .get("error_code")
        .and_then(|v| v.as_i64())
        .map(|n| n as i32);
    let error_type = root
        .get("error_type")
        .and_then(|v| v.as_str())
        .map(str::to_string);

    Ok(SonioxServerMessage {
        tokens,
        finished,
        error_code,
        error_type,
    })
}

pub fn classify_soniox_error(error_code: Option<i32>, error_type: Option<&str>) -> SonioxErrorDecision {
    let norm = error_type.unwrap_or("").trim().to_ascii_lowercase();
    if matches!(error_code, Some(401 | 403))
        || matches!(
            norm.as_str(),
            "authentication_error"
                | "invalid_api_key"
                | "unauthorized"
                | "forbidden"
                | "permission_denied"
                | "temporary_api_key_expired"
        )
    {
        return SonioxErrorDecision {
            kind: SonioxErrorKind::AuthFailure,
            should_reconnect: false,
            user_message: MSG_AUTH_FAILURE,
        };
    }

    if error_code == Some(402)
        || matches!(
            norm.as_str(),
            "insufficient_credits" | "payment_required" | "quota_exceeded"
        )
    {
        return SonioxErrorDecision {
            kind: SonioxErrorKind::InvalidRequest,
            should_reconnect: false,
            user_message: MSG_INSUFFICIENT_CREDITS,
        };
    }

    if norm == "connection_replaced" {
        return SonioxErrorDecision {
            kind: SonioxErrorKind::InvalidRequest,
            should_reconnect: false,
            user_message: MSG_CONNECTION_REPLACED,
        };
    }

    if error_code == Some(400)
        || matches!(
            norm.as_str(),
            "invalid_request" | "model_not_available" | "bad_request"
        )
    {
        return SonioxErrorDecision {
            kind: SonioxErrorKind::InvalidRequest,
            should_reconnect: false,
            user_message: MSG_INVALID_REQUEST,
        };
    }

    if error_code == Some(413) || norm == "max_duration_reached" {
        return SonioxErrorDecision {
            kind: SonioxErrorKind::MaxDurationReached,
            should_reconnect: true,
            user_message: MSG_MAX_DURATION,
        };
    }

    if matches!(error_code, Some(408 | 429 | 500 | 502 | 503 | 504))
        || matches!(
            norm.as_str(),
            "service_unavailable"
                | "internal_error"
                | "rate_limit_exceeded"
                | "request_timeout"
        )
    {
        return SonioxErrorDecision {
            kind: SonioxErrorKind::Transient,
            should_reconnect: true,
            user_message: MSG_TRANSIENT,
        };
    }

    SonioxErrorDecision {
        kind: SonioxErrorKind::Unknown,
        should_reconnect: true,
        user_message: MSG_UNKNOWN,
    }
}

pub struct SonioxTranscriptAssembler {
    id_prefix: String,
    engine_name: String,
    soft_split_char_limit: usize,
    final_original: String,
    non_final_original: String,
    final_translation: String,
    non_final_translation: String,
    final_source_lang_counts: HashMap<String, usize>,
    non_final_source_lang_counts: HashMap<String, usize>,
    final_fallback_lang_counts: HashMap<String, usize>,
    non_final_fallback_lang_counts: HashMap<String, usize>,
    sentence_seq: u64,
    active_start_ms: Option<i32>,
    active_end_ms: Option<i32>,
    last_closed_id: Option<String>,
    last_closed_source: String,
    last_closed_translation: String,
    last_closed_source_lang: Option<String>,
    last_closed_audio_start: Option<Duration>,
    last_closed_audio_end: Option<Duration>,
}

impl SonioxTranscriptAssembler {
    pub fn new(id_prefix: &str, engine_name: &str, soft_split_char_limit: usize) -> Self {
        Self {
            id_prefix: id_prefix.to_string(),
            engine_name: if engine_name.trim().is_empty() {
                "Soniox".to_string()
            } else {
                engine_name.to_string()
            },
            soft_split_char_limit: soft_split_char_limit.max(40),
            final_original: String::new(),
            non_final_original: String::new(),
            final_translation: String::new(),
            non_final_translation: String::new(),
            final_source_lang_counts: HashMap::new(),
            non_final_source_lang_counts: HashMap::new(),
            final_fallback_lang_counts: HashMap::new(),
            non_final_fallback_lang_counts: HashMap::new(),
            sentence_seq: 1,
            active_start_ms: None,
            active_end_ms: None,
            last_closed_id: None,
            last_closed_source: String::new(),
            last_closed_translation: String::new(),
            last_closed_source_lang: None,
            last_closed_audio_start: None,
            last_closed_audio_end: None,
        }
    }

    pub fn process(
        &mut self,
        message: &SonioxServerMessage,
        now: DateTime<Utc>,
        audio_origin: Option<Duration>,
    ) -> Vec<CaptionUpdate> {
        let mut updates = Vec::new();
        let had_non_final =
            !self.non_final_original.is_empty() || !self.non_final_translation.is_empty();
        self.non_final_original.clear();
        self.non_final_translation.clear();
        self.non_final_source_lang_counts.clear();
        self.non_final_fallback_lang_counts.clear();

        let mut dirty_active = had_non_final;
        let mut dirty_last_closed = false;

        for token in &message.tokens {
            if token.text == "<end>" {
                if self.has_active_content() {
                    updates.push(self.finalize_active_sentence(now, audio_origin, true));
                    dirty_active = false;
                }
                continue;
            }
            if token.text == "<fin>" {
                continue;
            }

            let is_translation = token.translation_status.eq_ignore_ascii_case("translation");
            if is_translation {
                if !self.has_active_content() && self.last_closed_id.is_some() {
                    if token.is_final {
                        self.last_closed_translation.push_str(&token.text);
                        if self.last_closed_source_lang.is_none() {
                            self.last_closed_source_lang =
                                normalize_lang(token.source_language.as_deref());
                        }
                        dirty_last_closed = true;
                    }
                    continue;
                }
                if token.is_final {
                    self.final_translation.push_str(&token.text);
                    increment_lang_count(
                        &mut self.final_fallback_lang_counts,
                        token.source_language.as_deref(),
                    );
                } else {
                    self.non_final_translation.push_str(&token.text);
                    increment_lang_count(
                        &mut self.non_final_fallback_lang_counts,
                        token.source_language.as_deref(),
                    );
                }
                dirty_active = true;
            } else {
                self.last_closed_id = None;
                self.last_closed_source_lang = None;

                if let Some(start_ms) = token.start_ms {
                    if self.active_start_ms.map_or(true, |s| start_ms < s) {
                        self.active_start_ms = Some(start_ms);
                    }
                }
                if let Some(end_ms) = token.end_ms {
                    if self.active_end_ms.map_or(true, |e| end_ms > e) {
                        self.active_end_ms = Some(end_ms);
                    }
                }

                if token.is_final {
                    self.final_original.push_str(&token.text);
                    increment_lang_count(
                        &mut self.final_source_lang_counts,
                        token.language.as_deref(),
                    );
                } else {
                    self.non_final_original.push_str(&token.text);
                    increment_lang_count(
                        &mut self.non_final_source_lang_counts,
                        token.language.as_deref(),
                    );
                }
                dirty_active = true;
            }

            if self.should_soft_split() {
                updates.push(self.finalize_active_sentence(now, audio_origin, false));
                dirty_active = false;
            }
        }

        if dirty_last_closed {
            if let Some(closed_id) = self.last_closed_id.clone() {
                let closed_target = self.last_closed_translation.trim().to_string();
                if !closed_target.is_empty() {
                    updates.push(CaptionUpdate::upsert(vec![CaptionSegment {
                        sentence_id: closed_id,
                        source_text: self.last_closed_source.clone(),
                        source_state: CaptionState::Final,
                        updated_at: now,
                        target_text: Some(closed_target),
                        translation_state: TranslationState::Final,
                        source_language: self.last_closed_source_lang.clone(),
                        engine_name: Some(self.engine_name.clone()),
                        audio_start: self.last_closed_audio_start,
                        audio_end: self.last_closed_audio_end,
                    }]));
                }
            }
        }

        if dirty_active && self.has_active_content() {
            updates.push(self.build_active_partial_update(now, audio_origin));
        }

        if message.finished {
            if let Some(fin_upd) = self.finalize_on_stream_finished(now, audio_origin) {
                updates.push(fin_upd);
            }
        }

        updates
    }

    pub fn flush_active(
        &mut self,
        now: DateTime<Utc>,
        audio_origin: Option<Duration>,
    ) -> Option<CaptionUpdate> {
        let mut segments = Vec::new();
        if let Some(closed_id) = self.last_closed_id.take() {
            if self.last_closed_translation.is_empty() {
                segments.push(CaptionSegment {
                    sentence_id: closed_id,
                    source_text: self.last_closed_source.clone(),
                    source_state: CaptionState::Final,
                    updated_at: now,
                    target_text: None,
                    translation_state: TranslationState::Interrupted,
                    source_language: self.last_closed_source_lang.take(),
                    engine_name: Some(self.engine_name.clone()),
                    audio_start: self.last_closed_audio_start,
                    audio_end: self.last_closed_audio_end,
                });
            }
        }
        self.last_closed_source_lang = None;

        if self.has_active_content() {
            let id = self.current_sentence_id();
            let source = combine(&self.final_original, &self.non_final_original);
            let final_trans = self.final_translation.trim().to_string();
            let has_non_final_trans = !self.non_final_translation.is_empty();
            let audio_start = to_session_time(self.active_start_ms, audio_origin);
            let audio_end = to_session_time(self.active_end_ms, audio_origin);
            let source_lang = self.resolve_active_source_language();

            let (target_text, translation_state) =
                if !final_trans.is_empty() && !has_non_final_trans {
                    (Some(final_trans), TranslationState::Final)
                } else {
                    (None, TranslationState::Interrupted)
                };

            self.sentence_seq += 1;
            self.clear_active_buffers();

            segments.push(CaptionSegment {
                sentence_id: id,
                source_text: source,
                source_state: CaptionState::Interrupted,
                updated_at: now,
                target_text,
                translation_state,
                source_language: source_lang,
                engine_name: Some(self.engine_name.clone()),
                audio_start,
                audio_end,
            });
        } else {
            self.clear_active_buffers();
        }

        if segments.is_empty() {
            None
        } else {
            Some(CaptionUpdate::upsert(segments))
        }
    }

    fn finalize_on_stream_finished(
        &mut self,
        now: DateTime<Utc>,
        audio_origin: Option<Duration>,
    ) -> Option<CaptionUpdate> {
        let mut segments = Vec::new();
        if let Some(closed_id) = self.last_closed_id.take() {
            if self.last_closed_translation.is_empty() {
                segments.push(CaptionSegment {
                    sentence_id: closed_id,
                    source_text: self.last_closed_source.clone(),
                    source_state: CaptionState::Final,
                    updated_at: now,
                    target_text: None,
                    translation_state: TranslationState::Interrupted,
                    source_language: self.last_closed_source_lang.take(),
                    engine_name: Some(self.engine_name.clone()),
                    audio_start: self.last_closed_audio_start,
                    audio_end: self.last_closed_audio_end,
                });
            }
        }
        self.last_closed_source_lang = None;

        if self.has_active_content() {
            let id = self.current_sentence_id();
            let source = combine(&self.final_original, &self.non_final_original);
            let translation = combine(&self.final_translation, &self.non_final_translation);
            let audio_start = to_session_time(self.active_start_ms, audio_origin);
            let audio_end = to_session_time(self.active_end_ms, audio_origin);
            let source_lang = self.resolve_active_source_language();

            let (target_text, translation_state) = if !translation.is_empty() {
                (Some(translation), TranslationState::Final)
            } else {
                (None, TranslationState::Interrupted)
            };

            self.sentence_seq += 1;
            self.clear_active_buffers();

            segments.push(CaptionSegment {
                sentence_id: id,
                source_text: source,
                source_state: CaptionState::Final,
                updated_at: now,
                target_text,
                translation_state,
                source_language: source_lang,
                engine_name: Some(self.engine_name.clone()),
                audio_start,
                audio_end,
            });
        } else {
            self.clear_active_buffers();
        }

        if segments.is_empty() {
            None
        } else {
            Some(CaptionUpdate::upsert(segments))
        }
    }

    fn has_active_content(&self) -> bool {
        !self.final_original.is_empty()
            || !self.non_final_original.is_empty()
            || !self.final_translation.is_empty()
            || !self.non_final_translation.is_empty()
    }

    fn should_soft_split(&self) -> bool {
        if self.final_original.chars().count() < self.soft_split_char_limit
            || !self.non_final_original.is_empty()
            || !self.non_final_translation.is_empty()
            || self.final_translation.is_empty()
        {
            return false;
        }
        ends_with_sentence_punctuation(self.final_original.trim_end())
            && ends_with_sentence_punctuation(self.final_translation.trim_end())
    }

    fn build_active_partial_update(
        &self,
        now: DateTime<Utc>,
        audio_origin: Option<Duration>,
    ) -> CaptionUpdate {
        let source = combine(&self.final_original, &self.non_final_original);
        let translation = combine(&self.final_translation, &self.non_final_translation);
        let (target_text, translation_state) = if !translation.is_empty() {
            (Some(translation), TranslationState::Partial)
        } else {
            (None, TranslationState::Pending)
        };
        CaptionUpdate::upsert(vec![CaptionSegment {
            sentence_id: self.current_sentence_id(),
            source_text: source,
            source_state: CaptionState::Partial,
            updated_at: now,
            target_text,
            translation_state,
            source_language: self.resolve_active_source_language(),
            engine_name: Some(self.engine_name.clone()),
            audio_start: to_session_time(self.active_start_ms, audio_origin),
            audio_end: to_session_time(self.active_end_ms, audio_origin),
        }])
    }

    fn finalize_active_sentence(
        &mut self,
        now: DateTime<Utc>,
        audio_origin: Option<Duration>,
        record_as_last_closed: bool,
    ) -> CaptionUpdate {
        let id = self.current_sentence_id();
        let source = combine(&self.final_original, &self.non_final_original);
        let translation = combine(&self.final_translation, &self.non_final_translation);
        let audio_start = to_session_time(self.active_start_ms, audio_origin);
        let audio_end = to_session_time(self.active_end_ms, audio_origin);
        let source_lang = self.resolve_active_source_language();

        let (target_text, translation_state) = if !translation.is_empty() {
            (Some(translation.clone()), TranslationState::Final)
        } else {
            (None, TranslationState::Pending)
        };

        if record_as_last_closed {
            self.last_closed_id = Some(id.clone());
            self.last_closed_source = source.clone();
            self.last_closed_translation.clear();
            if !translation.is_empty() {
                self.last_closed_translation.push_str(&translation);
            }
            self.last_closed_source_lang = source_lang.clone();
            self.last_closed_audio_start = audio_start;
            self.last_closed_audio_end = audio_end;
        } else {
            self.last_closed_id = None;
            self.last_closed_source_lang = None;
        }

        self.sentence_seq += 1;
        self.clear_active_buffers();

        CaptionUpdate::upsert(vec![CaptionSegment {
            sentence_id: id,
            source_text: source,
            source_state: CaptionState::Final,
            updated_at: now,
            target_text,
            translation_state,
            source_language: source_lang,
            engine_name: Some(self.engine_name.clone()),
            audio_start,
            audio_end,
        }])
    }

    fn current_sentence_id(&self) -> String {
        format!("{}S-{:04}", self.id_prefix, self.sentence_seq)
    }

    fn clear_active_buffers(&mut self) {
        self.final_original.clear();
        self.non_final_original.clear();
        self.final_translation.clear();
        self.non_final_translation.clear();
        self.final_source_lang_counts.clear();
        self.non_final_source_lang_counts.clear();
        self.final_fallback_lang_counts.clear();
        self.non_final_fallback_lang_counts.clear();
        self.active_start_ms = None;
        self.active_end_ms = None;
    }

    fn resolve_active_source_language(&self) -> Option<String> {
        pick_majority(&self.final_source_lang_counts)
            .or_else(|| pick_majority(&self.non_final_source_lang_counts))
            .or_else(|| pick_majority(&self.final_fallback_lang_counts))
            .or_else(|| pick_majority(&self.non_final_fallback_lang_counts))
    }
}

fn ends_with_sentence_punctuation(text: &str) -> bool {
    text.chars()
        .last()
        .is_some_and(|c| matches!(c, '.' | '?' | '!' | '。' | '？' | '！'))
}

fn increment_lang_count(counts: &mut HashMap<String, usize>, raw: Option<&str>) {
    if let Some(lang) = normalize_lang(raw) {
        *counts.entry(lang).or_insert(0) += 1;
    }
}

fn pick_majority(counts: &HashMap<String, usize>) -> Option<String> {
    counts
        .iter()
        .max_by(|(la, ca), (lb, cb)| ca.cmp(cb).then_with(|| lb.cmp(la)))
        .map(|(l, _)| l.clone())
}

fn normalize_lang(code: Option<&str>) -> Option<String> {
    let trimmed = code?.trim().to_ascii_lowercase();
    if trimmed.is_empty() || trimmed == "und" {
        None
    } else {
        Some(trimmed)
    }
}

fn combine(final_part: &str, non_final_part: &str) -> String {
    if non_final_part.is_empty() {
        final_part.trim().to_string()
    } else if final_part.is_empty() {
        non_final_part.trim().to_string()
    } else {
        format!("{final_part}{non_final_part}").trim().to_string()
    }
}

fn to_session_time(offset_ms: Option<i32>, origin: Option<Duration>) -> Option<Duration> {
    offset_ms.map(|ms| {
        let base = origin.unwrap_or(Duration::ZERO);
        if ms >= 0 {
            base + Duration::from_millis(ms as u64)
        } else {
            base.saturating_sub(Duration::from_millis((-ms) as u64))
        }
    })
}

fn soniox_ws_config() -> WebSocketConfig {
    let mut cfg = WebSocketConfig::default();
    cfg.max_message_size = Some(MAX_WS_MESSAGE_BYTES);
    cfg.max_frame_size = Some(MAX_WS_MESSAGE_BYTES);
    cfg
}

type WsStream = WebSocketStream<MaybeTlsStream<TcpStream>>;
type WsSink = SplitSink<WsStream, Message>;

static SONIOX_INSTANCE_SEQ: AtomicU64 = AtomicU64::new(0);

pub struct SonioxSpeechProvider {
    options: SonioxOptions,
    secrets: Arc<dyn SecretStore>,
    inner: Arc<Mutex<SonioxInner>>,
    last_send_epoch_ms: Arc<AtomicU64>,
}

struct SonioxInner {
    status: EngineStatus,
    stopping: bool,
    sink: Option<Arc<AsyncMutex<WsSink>>>,
    audio_origin: Option<Duration>,
    events_tx: Option<mpsc::UnboundedSender<EngineEvent>>,
    assembler: SonioxTranscriptAssembler,
    loop_cancel: Option<CancelToken>,
    recv_task: Option<JoinHandle<()>>,
    keepalive_task: Option<JoinHandle<()>>,
}

impl SonioxSpeechProvider {
    pub fn new(options: SonioxOptions, secrets: Arc<dyn SecretStore>) -> Self {
        let n = SONIOX_INSTANCE_SEQ.fetch_add(1, Ordering::Relaxed) + 1;
        let prefix = format!("X{n}-");
        let limit = options.soft_split_char_limit;
        Self {
            options,
            secrets,
            inner: Arc::new(Mutex::new(SonioxInner {
                status: EngineStatus::Stopped,
                stopping: false,
                sink: None,
                audio_origin: None,
                events_tx: None,
                assembler: SonioxTranscriptAssembler::new(&prefix, "Soniox", limit),
                loop_cancel: None,
                recv_task: None,
                keepalive_task: None,
            })),
            last_send_epoch_ms: Arc::new(AtomicU64::new(now_epoch_ms())),
        }
    }
}

fn now_epoch_ms() -> u64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_millis() as u64)
        .unwrap_or(0)
}

async fn connect_soniox_ws(
    options: &SonioxOptions,
    api_key: &str,
) -> Result<(WsSink, futures_util::stream::SplitStream<WsStream>), SonioxErrorDecision> {
    let mut req = options
        .endpoint
        .as_str()
        .into_client_request()
        .map_err(|_| SonioxErrorDecision {
            kind: SonioxErrorKind::InvalidRequest,
            should_reconnect: false,
            user_message: MSG_INVALID_REQUEST,
        })?;
    let auth_val = HeaderValue::from_str(&format!("Bearer {api_key}")).map_err(|_| {
        SonioxErrorDecision {
            kind: SonioxErrorKind::AuthFailure,
            should_reconnect: false,
            user_message: MSG_AUTH_FAILURE,
        }
    })?;
    req.headers_mut().insert("Authorization", auth_val);

    let ws_stream = match tokio::time::timeout(
        Duration::from_secs(10),
        connect_async_with_config(req, Some(soniox_ws_config()), false),
    )
    .await
    {
        Ok(Ok((ws, _))) => ws,
        Ok(Err(WsError::Http(resp))) => {
            let status = resp.status();
            if status == StatusCode::UNAUTHORIZED || status == StatusCode::FORBIDDEN {
                return Err(SonioxErrorDecision {
                    kind: SonioxErrorKind::AuthFailure,
                    should_reconnect: false,
                    user_message: MSG_AUTH_FAILURE,
                });
            }
            return Err(classify_soniox_error(Some(status.as_u16() as i32), None));
        }
        Ok(Err(_)) | Err(_) => {
            return Err(SonioxErrorDecision {
                kind: SonioxErrorKind::Transient,
                should_reconnect: true,
                user_message: MSG_TRANSIENT,
            });
        }
    };

    let (mut sink, read) = ws_stream.split();
    let cfg_json = build_config_json(options);
    if sink.send(Message::Text(cfg_json.into())).await.is_err() {
        return Err(SonioxErrorDecision {
            kind: SonioxErrorKind::Transient,
            should_reconnect: true,
            user_message: MSG_TRANSIENT,
        });
    }
    Ok((sink, read))
}

impl SpeechProvider for SonioxSpeechProvider {
    fn name(&self) -> &'static str {
        "Soniox"
    }

    fn status(&self) -> EngineStatus {
        self.inner
            .lock()
            .map(|g| g.status)
            .unwrap_or(EngineStatus::Stopped)
    }

    fn start(
        &self,
        events_tx: mpsc::UnboundedSender<EngineEvent>,
        ct: CancelToken,
    ) -> BoxFuture<'_, Result<(), String>> {
        let options = self.options.clone();
        let secrets = self.secrets.clone();
        let inner = self.inner.clone();
        let last_send = self.last_send_epoch_ms.clone();

        Box::pin(async move {
            if ct.is_cancelled() {
                return Err("취소되었습니다.".to_string());
            }

            {
                let mut guard = inner.lock().map_err(|_| "잠금 오류".to_string())?;
                if matches!(
                    guard.status,
                    EngineStatus::Connecting | EngineStatus::Running | EngineStatus::Reconnecting
                ) {
                    return Err("Soniox 엔진이 이미 실행 중입니다.".to_string());
                }
                guard.status = EngineStatus::Connecting;
                guard.stopping = false;
                guard.audio_origin = None;
                guard.events_tx = Some(events_tx.clone());
            }

            let api_key = match secrets.get(KEY_SONIOX_API) {
                Ok(Some(k)) if !k.trim().is_empty() => k,
                _ => {
                    if let Ok(mut g) = inner.lock() {
                        g.status = EngineStatus::Faulted;
                    }
                    let _ = events_tx.send(EngineEvent::Status {
                        status: EngineStatus::Faulted,
                        message: Some(MSG_MISSING_API_KEY.to_string()),
                    });
                    return Err(MSG_MISSING_API_KEY.to_string());
                }
            };

            let _ = events_tx.send(EngineEvent::Status {
                status: EngineStatus::Connecting,
                message: Some(MSG_CONNECTING.to_string()),
            });

            let (sink, read) = tokio::select! {
                _ = ct.cancelled() => {
                    if let Ok(mut g) = inner.lock() {
                        g.status = EngineStatus::Stopped;
                    }
                    return Err("취소되었습니다.".to_string());
                }
                res = connect_soniox_ws(&options, &api_key) => {
                    match res {
                        Ok(pair) => pair,
                        Err(decision) => {
                            let msg = if !decision.should_reconnect {
                                decision.user_message
                            } else {
                                MSG_INITIAL_CONNECT_FAILED
                            };
                            if let Ok(mut g) = inner.lock() {
                                g.status = EngineStatus::Faulted;
                            }
                            let _ = events_tx.send(EngineEvent::Status {
                                status: EngineStatus::Faulted,
                                message: Some(msg.to_string()),
                            });
                            return Err(msg.to_string());
                        }
                    }
                }
            };

            last_send.store(now_epoch_ms(), Ordering::Relaxed);
            let sink_arc = Arc::new(AsyncMutex::new(sink));
            let loop_cancel = CancelToken::new();

            let ka_interval = options.keepalive_interval;
            let ka_cancel = loop_cancel.clone();
            let ka_inner = inner.clone();
            let ka_last = last_send.clone();
            let keepalive_task = tokio::spawn(async move {
                loop {
                    tokio::select! {
                        _ = ka_cancel.cancelled() => break,
                        _ = tokio::time::sleep(ka_interval) => {}
                    }
                    let (is_stopping, sink_opt) = {
                        let Ok(g) = ka_inner.lock() else { break };
                        if g.stopping {
                            (true, None)
                        } else if g.status == EngineStatus::Running {
                            (false, g.sink.clone())
                        } else {
                            (false, None)
                        }
                    };
                    if is_stopping {
                        break;
                    }
                    let elapsed = now_epoch_ms().saturating_sub(ka_last.load(Ordering::Relaxed));
                    if elapsed < ka_interval.as_millis() as u64 {
                        continue;
                    }
                    if let Some(s_arc) = sink_opt {
                        let mut s = s_arc.lock().await;
                        if s.send(Message::Text(build_keepalive_json().into()))
                            .await
                            .is_ok()
                        {
                            ka_last.store(now_epoch_ms(), Ordering::Relaxed);
                        }
                    }
                }
            });

            let recv_inner = inner.clone();
            let recv_cancel = loop_cancel.clone();
            let recv_events = events_tx.clone();
            let recv_opts = options.clone();
            let recv_key = api_key;
            let recv_last = last_send.clone();
            let recv_task = tokio::spawn(async move {
                let mut current_read = read;
                let mut reconnect_attempts = 0usize;

                while !recv_cancel.is_cancelled() {
                    let disconnect_decision: Option<SonioxErrorDecision>;

                    loop {
                        let next_item = tokio::select! {
                            _ = recv_cancel.cancelled() => return,
                            item = current_read.next() => item,
                        };
                        let Some(msg_res) = next_item else {
                            let is_stopping =
                                recv_inner.lock().map(|g| g.stopping).unwrap_or(false);
                            if is_stopping {
                                return;
                            }
                            disconnect_decision = Some(SonioxErrorDecision {
                                kind: SonioxErrorKind::Transient,
                                should_reconnect: true,
                                user_message: MSG_TRANSIENT,
                            });
                            break;
                        };

                        match msg_res {
                            Ok(Message::Text(txt)) => {
                                let Ok(parsed) = parse_server_message(&txt) else {
                                    continue;
                                };
                                if parsed.error_code.is_some()
                                    || parsed
                                        .error_type
                                        .as_deref()
                                        .is_some_and(|s| !s.trim().is_empty())
                                {
                                    disconnect_decision = Some(classify_soniox_error(
                                        parsed.error_code,
                                        parsed.error_type.as_deref(),
                                    ));
                                    break;
                                }

                                // 정상 응답 수신 시에만 재연결 시도 횟수 초기화
                                reconnect_attempts = 0;
                                let updates = {
                                    let Ok(mut g) = recv_inner.lock() else { return };
                                    let origin = g.audio_origin;
                                    g.assembler.process(&parsed, Utc::now(), origin)
                                };
                                for upd in updates {
                                    let _ = recv_events.send(EngineEvent::Caption(upd));
                                }
                                if parsed.finished {
                                    return;
                                }
                            }
                            Ok(Message::Close(_)) | Err(_) => {
                                let is_stopping =
                                    recv_inner.lock().map(|g| g.stopping).unwrap_or(false);
                                if is_stopping {
                                    return;
                                }
                                disconnect_decision = Some(SonioxErrorDecision {
                                    kind: SonioxErrorKind::Transient,
                                    should_reconnect: true,
                                    user_message: MSG_TRANSIENT,
                                });
                                break;
                            }
                            Ok(_) => {}
                        }
                    }

                    let is_stopping = recv_inner.lock().map(|g| g.stopping).unwrap_or(false);
                    if recv_cancel.is_cancelled() || is_stopping {
                        return;
                    }
                    let Some(decision) = disconnect_decision else {
                        return;
                    };

                    // 기존 연결 정리 및 미확정 행 Interrupted
                    {
                        if let Ok(mut g) = recv_inner.lock() {
                            g.sink = None;
                            let origin = g.audio_origin;
                            if let Some(flushed) = g.assembler.flush_active(Utc::now(), origin) {
                                let _ = recv_events.send(EngineEvent::Caption(flushed));
                            }
                        }
                    }

                    if !decision.should_reconnect {
                        set_soniox_status(
                            &recv_inner,
                            &recv_events,
                            EngineStatus::Faulted,
                            Some(decision.user_message.to_string()),
                        );
                        return;
                    }

                    if decision.kind == SonioxErrorKind::MaxDurationReached {
                        set_soniox_status(
                            &recv_inner,
                            &recv_events,
                            EngineStatus::Reconnecting,
                            Some(decision.user_message.to_string()),
                        );
                        match connect_soniox_ws(&recv_opts, &recv_key).await {
                            Ok((next_sink, next_read)) => {
                                if !activate_reconnected(
                                    &recv_inner,
                                    &recv_cancel,
                                    next_sink,
                                    &recv_last,
                                ) {
                                    return;
                                }
                                current_read = next_read;
                                set_soniox_status(&recv_inner, &recv_events, EngineStatus::Running, None);
                                continue;
                            }
                            Err(inner_dec) if !inner_dec.should_reconnect => {
                                set_soniox_status(
                                    &recv_inner,
                                    &recv_events,
                                    EngineStatus::Faulted,
                                    Some(inner_dec.user_message.to_string()),
                                );
                                return;
                            }
                            Err(_) => {}
                        }
                    }

                    let mut reconnected = false;
                    while !recv_cancel.is_cancelled() {
                        if recv_inner.lock().map(|g| g.stopping).unwrap_or(true) {
                            return;
                        }
                        reconnect_attempts += 1;
                        if reconnect_attempts > recv_opts.max_reconnect_attempts {
                            set_soniox_status(
                                &recv_inner,
                                &recv_events,
                                EngineStatus::Faulted,
                                Some(MSG_RECONNECT_EXHAUSTED.to_string()),
                            );
                            return;
                        }

                        let delay = compute_backoff(
                            reconnect_attempts,
                            recv_opts.initial_backoff,
                            recv_opts.max_backoff,
                        );
                        set_soniox_status(
                            &recv_inner,
                            &recv_events,
                            EngineStatus::Reconnecting,
                            Some(format!(
                                "Soniox 연결이 끊어져 재연결 중입니다 ({reconnect_attempts}/{}).",
                                recv_opts.max_reconnect_attempts
                            )),
                        );

                        tokio::select! {
                            _ = recv_cancel.cancelled() => return,
                            _ = tokio::time::sleep(delay) => {}
                        }

                        match connect_soniox_ws(&recv_opts, &recv_key).await {
                            Ok((next_sink, next_read)) => {
                                if !activate_reconnected(
                                    &recv_inner,
                                    &recv_cancel,
                                    next_sink,
                                    &recv_last,
                                ) {
                                    return;
                                }
                                current_read = next_read;
                                set_soniox_status(
                                    &recv_inner,
                                    &recv_events,
                                    EngineStatus::Running,
                                    None,
                                );
                                reconnected = true;
                                break;
                            }
                            Err(inner_dec) if !inner_dec.should_reconnect => {
                                set_soniox_status(
                                    &recv_inner,
                                    &recv_events,
                                    EngineStatus::Faulted,
                                    Some(inner_dec.user_message.to_string()),
                                );
                                return;
                            }
                            Err(_) => {}
                        }
                    }

                    if !reconnected {
                        return;
                    }
                }
            });

            {
                let mut guard = inner.lock().map_err(|_| "잠금 오류".to_string())?;
                guard.sink = Some(sink_arc);
                guard.loop_cancel = Some(loop_cancel);
                guard.recv_task = Some(recv_task);
                guard.keepalive_task = Some(keepalive_task);
                guard.status = EngineStatus::Running;
            }
            let _ = events_tx.send(EngineEvent::Status {
                status: EngineStatus::Running,
                message: None,
            });
            Ok(())
        })
    }

    fn send_audio(&self, chunk: AudioChunk) -> BoxFuture<'_, Result<(), String>> {
        let inner = self.inner.clone();
        let last_send = self.last_send_epoch_ms.clone();
        Box::pin(async move {
            if chunk.data.is_empty() {
                return Ok(());
            }
            let sink = {
                let Ok(mut guard) = inner.lock() else {
                    return Ok(());
                };
                if guard.stopping || guard.status != EngineStatus::Running {
                    // 재연결/정지 중에는 오디오 폐기
                    return Ok(());
                }
                if guard.audio_origin.is_none() {
                    guard.audio_origin = Some(chunk.captured_at);
                }
                guard.sink.clone()
            };
            let Some(sink_arc) = sink else {
                return Ok(());
            };
            let mut s = sink_arc.lock().await;
            if s.send(Message::Binary(chunk.data.into())).await.is_ok() {
                last_send.store(now_epoch_ms(), Ordering::Relaxed);
            }
            Ok(())
        })
    }

    fn stop(&self) -> BoxFuture<'_, ()> {
        let inner = self.inner.clone();
        let drain_timeout = self.options.stop_drain_timeout;
        Box::pin(async move {
            let (sink, loop_cancel, recv_task, keepalive_task, events_tx) = {
                let Ok(mut guard) = inner.lock() else {
                    return;
                };
                guard.stopping = true;
                (
                    guard.sink.take(),
                    guard.loop_cancel.take(),
                    guard.recv_task.take(),
                    guard.keepalive_task.take(),
                    guard.events_tx.clone(),
                )
            };

            let mut eos_sent = false;
            if let Some(sink_arc) = &sink {
                let mut s = sink_arc.lock().await;
                // Soniox EOS 계약: 빈 Text 프레임("") 전송
                if s.send(Message::Text("".into())).await.is_ok() {
                    eos_sent = true;
                }
            }

            if let Some(mut rt) = recv_task {
                if eos_sent {
                    tokio::select! {
                        _ = &mut rt => {}
                        _ = tokio::time::sleep(drain_timeout) => {
                            if let Some(c) = &loop_cancel {
                                c.cancel();
                            }
                            let _ = rt.await;
                        }
                    }
                } else {
                    if let Some(c) = &loop_cancel {
                        c.cancel();
                    }
                    let _ = rt.await;
                }
            }

            if let Some(c) = loop_cancel {
                c.cancel();
            }
            if let Some(kt) = keepalive_task {
                let _ = kt.await;
            }
            if let Some(sink_arc) = sink {
                let mut s = sink_arc.lock().await;
                let _ = s
                    .send(Message::Close(Some(CloseFrame {
                        code: CloseCode::Normal,
                        reason: "client_stop".into(),
                    })))
                    .await;
                let _ = s.close().await;
            }

            if let Some(tx) = &events_tx {
                if let Ok(mut g) = inner.lock() {
                    let origin = g.audio_origin;
                    if let Some(flushed) = g.assembler.flush_active(Utc::now(), origin) {
                        let _ = tx.send(EngineEvent::Caption(flushed));
                    }
                }
            }

            let emit_stopped = {
                if let Ok(mut guard) = inner.lock() {
                    if guard.status != EngineStatus::Faulted {
                        guard.status = EngineStatus::Stopped;
                        true
                    } else {
                        false
                    }
                } else {
                    false
                }
            };
            if emit_stopped {
                if let Some(tx) = &events_tx {
                    let _ = tx.send(EngineEvent::Status {
                        status: EngineStatus::Stopped,
                        message: None,
                    });
                }
            }
        })
    }
}

fn set_soniox_status(
    inner: &Arc<Mutex<SonioxInner>>,
    events_tx: &mpsc::UnboundedSender<EngineEvent>,
    status: EngineStatus,
    message: Option<String>,
) {
    if let Ok(mut g) = inner.lock() {
        g.status = status;
    }
    let _ = events_tx.send(EngineEvent::Status { status, message });
}

fn activate_reconnected(
    inner: &Arc<Mutex<SonioxInner>>,
    cancel: &CancelToken,
    sink: WsSink,
    last_send: &Arc<AtomicU64>,
) -> bool {
    let Ok(mut g) = inner.lock() else {
        return false;
    };
    if g.stopping || cancel.is_cancelled() {
        return false;
    }
    g.sink = Some(Arc::new(AsyncMutex::new(sink)));
    g.audio_origin = None;
    last_send.store(now_epoch_ms(), Ordering::Relaxed);
    true
}

fn compute_backoff(attempt: usize, initial: Duration, max: Duration) -> Duration {
    let exp = 2u32.saturating_pow((attempt.saturating_sub(1)) as u32);
    let ms = initial.as_millis().saturating_mul(exp as u128);
    let capped = ms.min(max.as_millis());
    Duration::from_millis(capped as u64)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::secrets::InMemorySecretStore;
    use tokio::net::TcpListener;
    use tokio_tungstenite::accept_hdr_async;
    use tokio_tungstenite::tungstenite::handshake::server::{Request, Response};

    #[test]
    fn language_hints_fallback_and_case_insensitive_dedup() {
        assert_eq!(build_language_hints(None, "ko"), vec!["en", "ko"]);
        assert_eq!(build_language_hints(Some("  "), "ko"), vec!["en", "ko"]);
        assert_eq!(build_language_hints(Some("KO"), "ko"), vec!["KO"]);
        assert_eq!(build_language_hints(Some("ja"), "ko"), vec!["ja", "ko"]);
    }

    #[test]
    fn soniox_config_serializes_and_omits_context_terms() {
        let mut opts = SonioxOptions::default();
        let cfg_empty: Value = serde_json::from_str(&build_config_json(&opts)).unwrap();
        assert!(cfg_empty.get("context").is_none());

        opts.context_terms = vec![
            " Silfex ".to_string(),
            "".to_string(),
            "Lam Research".to_string(),
        ];
        let cfg_with: Value = serde_json::from_str(&build_config_json(&opts)).unwrap();
        assert_eq!(
            cfg_with["context"]["terms"],
            json!(["Silfex", "Lam Research"])
        );
    }

    #[test]
    fn assembler_handles_end_fin_delayed_translation_and_flush() {
        let mut asm = SonioxTranscriptAssembler::new("X1-", "Soniox", 200);
        let now = Utc::now();

        // 부분 -> <end> -> 지연 번역
        let msg1 = SonioxServerMessage {
            tokens: vec![
                SonioxToken {
                    text: "Hello ".into(),
                    is_final: true,
                    translation_status: "none".into(),
                    language: Some("en".into()),
                    source_language: None,
                    start_ms: Some(0),
                    end_ms: Some(500),
                },
                SonioxToken {
                    text: "world".into(),
                    is_final: true,
                    translation_status: "none".into(),
                    language: Some("en".into()),
                    source_language: None,
                    start_ms: Some(500),
                    end_ms: Some(900),
                },
                SonioxToken {
                    text: "<end>".into(),
                    is_final: true,
                    translation_status: "none".into(),
                    language: None,
                    source_language: None,
                    start_ms: None,
                    end_ms: None,
                },
                SonioxToken {
                    text: "<fin>".into(),
                    is_final: true,
                    translation_status: "none".into(),
                    language: None,
                    source_language: None,
                    start_ms: None,
                    end_ms: None,
                },
            ],
            finished: false,
            error_code: None,
            error_type: None,
        };
        let u1 = asm.process(&msg1, now, None);
        assert_eq!(u1.len(), 1);
        assert_eq!(u1[0].segments[0].sentence_id, "X1-S-0001");
        assert_eq!(u1[0].segments[0].source_state, CaptionState::Final);
        assert_eq!(u1[0].segments[0].translation_state, TranslationState::Pending);

        // 지연 번역 도착
        let msg2 = SonioxServerMessage {
            tokens: vec![SonioxToken {
                text: "안녕 세계".into(),
                is_final: true,
                translation_status: "translation".into(),
                language: Some("ko".into()),
                source_language: Some("en".into()),
                start_ms: None,
                end_ms: None,
            }],
            finished: false,
            error_code: None,
            error_type: None,
        };
        let u2 = asm.process(&msg2, now, None);
        assert_eq!(u2.len(), 1);
        assert_eq!(u2[0].segments[0].sentence_id, "X1-S-0001");
        assert_eq!(u2[0].segments[0].target_text.as_deref(), Some("안녕 세계"));
        assert_eq!(u2[0].segments[0].translation_state, TranslationState::Final);

        // 미확정 문장 FlushActive
        let msg3 = SonioxServerMessage {
            tokens: vec![SonioxToken {
                text: "Next".into(),
                is_final: false,
                translation_status: "none".into(),
                language: Some("en".into()),
                source_language: None,
                start_ms: None,
                end_ms: None,
            }],
            finished: false,
            error_code: None,
            error_type: None,
        };
        let _ = asm.process(&msg3, now, None);
        let flushed = asm.flush_active(now, None).unwrap();
        assert_eq!(flushed.segments[0].sentence_id, "X1-S-0002");
        assert_eq!(flushed.segments[0].source_state, CaptionState::Interrupted);
    }

    #[test]
    fn error_classifier_handles_auth_credits_replaced_invalid_maxdur_and_transient() {
        let auth = classify_soniox_error(Some(401), None);
        assert_eq!(auth.kind, SonioxErrorKind::AuthFailure);
        assert!(!auth.should_reconnect);

        let credits = classify_soniox_error(Some(402), Some("insufficient_credits"));
        assert!(!credits.should_reconnect);
        assert_eq!(credits.user_message, MSG_INSUFFICIENT_CREDITS);

        let replaced = classify_soniox_error(None, Some("connection_replaced"));
        assert!(!replaced.should_reconnect);
        assert_eq!(replaced.user_message, MSG_CONNECTION_REPLACED);

        let maxdur = classify_soniox_error(Some(413), Some("max_duration_reached"));
        assert_eq!(maxdur.kind, SonioxErrorKind::MaxDurationReached);
        assert!(maxdur.should_reconnect);

        let transient = classify_soniox_error(Some(503), None);
        assert_eq!(transient.kind, SonioxErrorKind::Transient);
        assert!(transient.should_reconnect);
    }

    #[tokio::test]
    async fn soniox_mock_ws_eos_drain_and_reconnect() {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();

        let server = tokio::spawn(async move {
            // 1차 연결: config 수신 후 강제 끊김(재연결 유발)
            {
                let (stream, _) = listener.accept().await.unwrap();
                let mut ws = accept_hdr_async(stream, |req: &Request, resp: Response| {
                    let auth = req
                        .headers()
                        .get("Authorization")
                        .and_then(|v| v.to_str().ok());
                    assert_eq!(auth, Some("Bearer soniox-secret-key"));
                    Ok(resp)
                })
                .await
                .unwrap();
                let cfg = ws.next().await.unwrap().unwrap();
                let cfg_val: Value = serde_json::from_str(cfg.to_text().unwrap()).unwrap();
                assert_eq!(cfg_val["audio_format"], "pcm_s16le");
                assert_eq!(cfg_val["sample_rate"], 16000);
                assert_eq!(cfg_val["num_channels"], 1);
                let _ = ws.close(None).await;
            }

            // 2차 재연결: 토큰 및 빈 프레임 EOS 수신 후 finished: true 응답
            {
                let (stream, _) = listener.accept().await.unwrap();
                let mut ws = tokio_tungstenite::accept_async(stream).await.unwrap();
                let _cfg = ws.next().await.unwrap().unwrap();
                ws.send(Message::Text(
                    r#"{"tokens":[{"text":"Reconnected","is_final":true,"translation_status":"none","language":"en"},{"text":"<end>","is_final":true,"translation_status":"none"}]}"#.into(),
                ))
                .await
                .unwrap();

                while let Some(Ok(msg)) = ws.next().await {
                    if let Message::Text(t) = msg {
                        if t.as_str().is_empty() {
                            ws.send(Message::Text(r#"{"finished":true}"#.into()))
                                .await
                                .unwrap();
                            break;
                        }
                    }
                }
            }
        });

        let secrets = Arc::new(InMemorySecretStore::new());
        secrets.set(KEY_SONIOX_API, "soniox-secret-key").unwrap();
        let mut opts = SonioxOptions::default();
        opts.endpoint = format!("ws://127.0.0.1:{}/transcribe-websocket", addr.port());
        opts.initial_backoff = Duration::from_millis(20);
        opts.max_backoff = Duration::from_millis(50);

        let provider = SonioxSpeechProvider::new(opts, secrets);
        let (tx, mut rx) = mpsc::unbounded_channel();
        provider.start(tx, CancelToken::new()).await.unwrap();

        let mut saw_reconnecting = false;
        let mut saw_reconnected_caption = false;
        while let Ok(Some(ev)) = tokio::time::timeout(Duration::from_secs(3), rx.recv()).await {
            match ev {
                EngineEvent::Status {
                    status: EngineStatus::Reconnecting,
                    ..
                } => saw_reconnecting = true,
                EngineEvent::Caption(u)
                    if u.segments
                        .iter()
                        .any(|s| s.source_text == "Reconnected") =>
                {
                    saw_reconnected_caption = true;
                    break;
                }
                _ => {}
            }
        }
        assert!(saw_reconnecting);
        assert!(saw_reconnected_caption);

        provider.stop().await;
        assert_eq!(provider.status(), EngineStatus::Stopped);
        server.await.unwrap();
    }
}
