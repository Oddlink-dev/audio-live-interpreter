pub mod cohere;
pub mod fake;
pub mod soniox;

use std::future::Future;
use std::pin::Pin;
use std::sync::Arc;

use tokio::sync::{mpsc, watch};

use crate::audio::AudioChunk;
use crate::captions::CaptionUpdate;
use crate::glossary::GlossaryEntry;
use crate::ipc::{EngineOptionDto, EngineStatus};
use crate::validation::{is_private_websocket_url, try_normalize_websocket_url};

pub type BoxFuture<'a, T> = Pin<Box<dyn Future<Output = T> + Send + 'a>>;

#[derive(Clone)]
pub struct CancelToken {
    tx: Arc<watch::Sender<bool>>,
    rx: watch::Receiver<bool>,
}

impl Default for CancelToken {
    fn default() -> Self {
        Self::new()
    }
}

impl CancelToken {
    pub fn new() -> Self {
        let (tx, rx) = watch::channel(false);
        Self {
            tx: Arc::new(tx),
            rx,
        }
    }

    pub fn cancel(&self) {
        let _ = self.tx.send(true);
    }

    pub fn is_cancelled(&self) -> bool {
        *self.tx.borrow()
    }

    pub async fn cancelled(&self) {
        let mut rx = self.rx.clone();
        let _ = rx.wait_for(|&v| v).await;
    }
}

pub struct EngineIds;

impl EngineIds {
    pub const FAKE: &'static str = "fake";
    pub const SONIOX: &'static str = "soniox";
    pub const COHERE: &'static str = "cohere";
    pub const WHISPER: &'static str = "whisper";
    pub const COMPARE: &'static str = "compare";

    pub fn is_supported(id: &str) -> bool {
        matches!(id, Self::FAKE | Self::COHERE | Self::SONIOX)
    }

    pub fn supported_options() -> Vec<EngineOptionDto> {
        vec![
            EngineOptionDto {
                id: Self::COHERE.to_string(),
                display_name: "Cohere Transcribe 2 Nano (원격 서버 · 번역)".to_string(),
            },
            EngineOptionDto {
                id: Self::SONIOX.to_string(),
                display_name: "Soniox (실시간 번역)".to_string(),
            },
            EngineOptionDto {
                id: Self::FAKE.to_string(),
                display_name: "가짜 엔진 (데모/테스트)".to_string(),
            },
        ]
    }
}

#[derive(Debug, Clone)]
pub enum EngineEvent {
    Caption(CaptionUpdate),
    Status {
        status: EngineStatus,
        message: Option<String>,
    },
    Warning(String),
}

/// 모든 음성 인식·번역 엔진 어댑터의 공통 계약.
pub trait SpeechProvider: Send + Sync {
    fn name(&self) -> &'static str;
    fn status(&self) -> EngineStatus;
    fn start(
        &self,
        events_tx: mpsc::UnboundedSender<EngineEvent>,
        ct: CancelToken,
    ) -> BoxFuture<'_, Result<(), String>>;
    fn send_audio(&self, chunk: AudioChunk) -> BoxFuture<'_, Result<(), String>>;
    fn stop(&self) -> BoxFuture<'_, ()>;
    /// 통역 실행 중 재연결 없이 용어사전을 동적으로 갱신한다(지원 엔진만 구현).
    fn update_glossary(
        &self,
        _entries: Vec<GlossaryEntry>,
        _terms: Vec<String>,
    ) -> BoxFuture<'_, ()> {
        Box::pin(async {})
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PreflightResult {
    pub can_start: bool,
    pub notices: Vec<String>,
}

pub struct EnginePreflight;

impl EnginePreflight {
    pub const MISSING_SONIOX_KEY: &'static str =
        "Soniox API 키가 없습니다 — [설정]에서 입력하세요";
    pub const INVALID_REMOTE_SERVER_URL: &'static str =
        "Cohere 원격 서버 주소가 올바르지 않습니다 — [설정]에서 외부 도메인은 wss://, 사설(Tailscale/로컬)은 ws:// 또는 wss:// 주소를 입력하세요";
    pub const MISSING_REMOTE_TOKEN: &'static str =
        "Cohere 원격 서버 토큰이 없습니다 — [설정]에서 입력하세요";

    pub fn evaluate(
        engine_id: &str,
        has_soniox_key: bool,
        remote_server_url: Option<&str>,
        has_remote_token: bool,
    ) -> PreflightResult {
        let mut notices = Vec::new();
        let mut ok = true;

        if engine_id == EngineIds::SONIOX && !has_soniox_key {
            notices.push(Self::MISSING_SONIOX_KEY.to_string());
            ok = false;
        }
        if engine_id == EngineIds::COHERE {
            if try_normalize_websocket_url(remote_server_url).is_err() {
                notices.push(Self::INVALID_REMOTE_SERVER_URL.to_string());
                ok = false;
            }
            if !has_remote_token {
                notices.push(Self::MISSING_REMOTE_TOKEN.to_string());
                ok = false;
            }
        }

        PreflightResult {
            can_start: ok,
            notices,
        }
    }
}

pub struct EngineTransmission;

impl EngineTransmission {
    pub const SONIOX_DISCLOSURE: &'static str =
        "Soniox 모드는 회의 음성을 외부 서비스로 전송합니다. 회사 보안 승인 후에만 사용하세요.";
    pub const COHERE_EXTERNAL_DISCLOSURE: &'static str =
        "Cohere 원격 서버(공용 도메인) 모드는 회의 음성을 외부 서버(wss://)로 암호화 전송합니다. 회사 보안 승인 후에만 사용하세요.";

    pub fn sends_externally(engine_id: Option<&str>, remote_server_url: Option<&str>) -> bool {
        match engine_id {
            Some(EngineIds::SONIOX) | Some(EngineIds::COMPARE) => true,
            Some(EngineIds::COHERE) => !is_private_websocket_url(remote_server_url),
            _ => false,
        }
    }

    pub fn external_disclosure(
        engine_id: Option<&str>,
        remote_server_url: Option<&str>,
    ) -> Option<&'static str> {
        if !Self::sends_externally(engine_id, remote_server_url) {
            return None;
        }
        if engine_id == Some(EngineIds::COHERE) {
            Some(Self::COHERE_EXTERNAL_DISCLOSURE)
        } else {
            Some(Self::SONIOX_DISCLOSURE)
        }
    }

    pub fn status_text(
        active_engine_id: Option<&str>,
        selected_engine_id: Option<&str>,
        running: bool,
        remote_server_url: Option<&str>,
    ) -> String {
        if active_engine_id.is_some() || running {
            return Self::status_text_for_active(active_engine_id, remote_server_url);
        }

        match selected_engine_id {
            Some(EngineIds::SONIOX) | Some(EngineIds::COMPARE) => {
                "외부 전송: 없음(대기) — 시작하면 Soniox로 전송".to_string()
            }
            Some(EngineIds::COHERE) => {
                if is_private_websocket_url(remote_server_url) {
                    "전송: 대기 (원격 서버)".to_string()
                } else {
                    "외부 전송: 없음(대기) — 시작하면 원격 서버로 전송(암호화)".to_string()
                }
            }
            _ => "외부 전송: 없음(대기)".to_string(),
        }
    }

    fn status_text_for_active(
        active_engine_id: Option<&str>,
        remote_server_url: Option<&str>,
    ) -> String {
        match active_engine_id {
            Some(EngineIds::SONIOX) | Some(EngineIds::COMPARE) => {
                "외부 전송: Soniox".to_string()
            }
            Some(EngineIds::COHERE) => {
                if is_private_websocket_url(remote_server_url) {
                    "전송: 원격 서버 (사설)".to_string()
                } else {
                    "외부 전송: 원격 서버 (암호화)".to_string()
                }
            }
            _ => "외부 전송: 없음".to_string(),
        }
    }
}

pub struct EngineNoticeMapper;

impl EngineNoticeMapper {
    pub const RECONNECTING: &'static str =
        "엔진 연결이 끊겨 재연결 중입니다 — 잠시 기다려 주세요.";
    pub const RECONNECTED: &'static str = "엔진 연결이 복구되었습니다.";
    pub const AUTH_FAILED: &'static str =
        "Soniox API 키 인증에 실패했습니다 — [설정]에서 키를 확인하세요.";
    pub const RECONNECT_FAILED: &'static str =
        "재연결에 실패했습니다 — 통역을 중지 후 다시 시작하세요.";
    pub const INITIAL_CONNECT_FAILED: &'static str =
        "Soniox 서버에 연결하지 못했습니다 — 네트워크 연결을 확인한 뒤 다시 시작하세요.";
    pub const INSUFFICIENT_CREDITS: &'static str =
        "Soniox 계정의 크레딧 또는 사용 한도가 부족합니다 — Soniox 계정 상태를 확인한 뒤 다시 시작하세요.";
    pub const CONNECTION_REPLACED: &'static str =
        "같은 Soniox 키를 쓰는 다른 연결 때문에 이 연결이 종료되었습니다 — 다른 곳의 사용을 멈춘 뒤 다시 시작하세요.";
    pub const INVALID_REQUEST: &'static str =
        "Soniox 요청 설정이 올바르지 않습니다 — [설정]에서 모델명과 언어 힌트를 확인하세요.";
    pub const COHERE_INVALID_ENDPOINT: &'static str =
        "Cohere 원격 서버 주소가 올바르지 않습니다 — [설정]에서 외부 도메인은 wss://, 사설(Tailscale/로컬)은 ws:// 또는 wss:// 주소를 확인하세요.";
    pub const COHERE_MISSING_TOKEN: &'static str = EnginePreflight::MISSING_REMOTE_TOKEN;
    pub const COHERE_AUTH_FAILED: &'static str =
        "Cohere 원격 서버 토큰 인증에 실패했습니다 — [설정]에서 토큰을 확인하세요.";
    pub const COHERE_RATE_LIMITED: &'static str =
        "Cohere 원격 서버 요청이 제한되었습니다 — 잠시 후 다시 시도하세요.";
    pub const COHERE_INITIAL_CONNECT_FAILED: &'static str =
        "Cohere 원격 서버에 연결하지 못했습니다 — 서버 주소와 네트워크를 확인한 뒤 다시 시작하세요.";
    pub const COHERE_SERVER_ERROR: &'static str =
        "Cohere 원격 서버 처리 중 오류가 발생했습니다 — 서버 상태를 확인한 뒤 다시 시작하세요.";
    pub const COHERE_CONNECTION_LOST: &'static str =
        "Cohere 원격 서버 연결이 끊어졌습니다 — 서버 상태를 확인한 뒤 통역을 중지 후 다시 시작하세요.";
    pub const ENGINE_FAULTED: &'static str =
        "엔진 오류로 자막 처리를 멈췄습니다 — 통역을 중지 후 다시 시작하세요. 원음 재생은 영향 없습니다.";

    pub fn for_status(status: EngineStatus, provider_message: Option<&str>) -> Option<&'static str> {
        match status {
            EngineStatus::Reconnecting => Some(Self::RECONNECTING),
            EngineStatus::Faulted => {
                let msg = provider_message.unwrap_or("");
                Some(match msg {
                    soniox::MSG_MISSING_API_KEY => EnginePreflight::MISSING_SONIOX_KEY,
                    soniox::MSG_AUTH_FAILURE => Self::AUTH_FAILED,
                    soniox::MSG_RECONNECT_EXHAUSTED => Self::RECONNECT_FAILED,
                    soniox::MSG_INITIAL_CONNECT_FAILED => Self::INITIAL_CONNECT_FAILED,
                    soniox::MSG_INSUFFICIENT_CREDITS => Self::INSUFFICIENT_CREDITS,
                    soniox::MSG_CONNECTION_REPLACED => Self::CONNECTION_REPLACED,
                    soniox::MSG_INVALID_REQUEST => Self::INVALID_REQUEST,
                    cohere::MSG_INVALID_ENDPOINT => Self::COHERE_INVALID_ENDPOINT,
                    cohere::MSG_MISSING_TOKEN => Self::COHERE_MISSING_TOKEN,
                    cohere::MSG_AUTH_FAILURE => Self::COHERE_AUTH_FAILED,
                    cohere::MSG_RATE_LIMITED => Self::COHERE_RATE_LIMITED,
                    cohere::MSG_INITIAL_CONNECT_FAILED => Self::COHERE_INITIAL_CONNECT_FAILED,
                    cohere::MSG_SERVER_ERROR => Self::COHERE_SERVER_ERROR,
                    cohere::MSG_SEND_FAILED | cohere::MSG_CONNECTION_LOST => {
                        Self::COHERE_CONNECTION_LOST
                    }
                    _ => Self::ENGINE_FAULTED,
                })
            }
            _ => None,
        }
    }
}
