use std::collections::HashMap;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use chrono::Utc;
use futures_util::stream::SplitSink;
use futures_util::{SinkExt, StreamExt};
use serde_json::{json, Value};
use tokio::net::TcpStream;
use tokio::sync::{mpsc, oneshot, Mutex as AsyncMutex};
use tokio::task::JoinHandle;
use tokio_tungstenite::tungstenite::client::IntoClientRequest;
use tokio_tungstenite::tungstenite::http::{HeaderValue, StatusCode};
use tokio_tungstenite::tungstenite::protocol::frame::coding::CloseCode;
use tokio_tungstenite::tungstenite::protocol::{CloseFrame, WebSocketConfig};
use tokio_tungstenite::tungstenite::{Error as WsError, Message};
use tokio_tungstenite::{connect_async_with_config, MaybeTlsStream, WebSocketStream};
use url::Url;

use crate::audio::AudioChunk;
use crate::captions::{CaptionSegment, CaptionUpdate};
use crate::engines::{BoxFuture, CancelToken, EngineEvent, SpeechProvider};
use crate::glossary::GlossaryEntry;
use crate::ipc::{CaptionState, EngineStatus, TranslationState};
use crate::secrets::{SecretStore, KEY_REMOTE_SERVER_TOKEN};
use crate::validation::{is_allowed_websocket_uri, is_valid_remote_token};

pub const MAX_WS_MESSAGE_BYTES: usize = 1024 * 1024; // 1 MiB
pub const PING_INTERVAL: Duration = Duration::from_secs(30);
pub const RUNTIME_TOKEN_REVOKED_CLOSE_CODE: u16 = 4001;

pub const MSG_CONNECTING: &str = "Cohere 원격 서버에 연결 중입니다.";
pub const MSG_INVALID_ENDPOINT: &str =
    "Cohere 원격 서버 주소가 올바르지 않습니다 — [설정]에서 주소를 확인하세요.";
pub const MSG_MISSING_TOKEN: &str =
    "Cohere 원격 서버 토큰이 없습니다 — [설정]에서 입력하세요";
pub const MSG_AUTH_FAILURE: &str =
    "Cohere 원격 서버 토큰 인증에 실패했습니다 — [설정]에서 토큰을 확인하세요.";
pub const MSG_RATE_LIMITED: &str =
    "Cohere 원격 서버 요청이 제한되었습니다 — 잠시 후 다시 시도하세요.";
pub const MSG_INITIAL_CONNECT_FAILED: &str =
    "Cohere 원격 서버 초기 연결에 실패했습니다 — 서버와 네트워크를 확인하세요.";
pub const MSG_SERVER_ERROR: &str =
    "Cohere 원격 서버에서 오류가 발생했습니다 — 서버 상태를 확인한 뒤 다시 시작하세요.";
pub const MSG_SEND_FAILED: &str =
    "Cohere 원격 서버로 오디오 전송 중 연결이 끊어졌습니다 — 통역을 중지 후 다시 시작하세요.";
pub const MSG_CONNECTION_LOST: &str =
    "Cohere 원격 서버 연결이 끊어졌습니다 — 통역을 중지 후 다시 시작하세요.";
pub const MSG_SERVER_WARNING: &str =
    "장시간 음성이 감지되지 않았습니다 — 회의가 끝났다면 통역을 중지해 주세요.";

#[derive(Debug, Clone)]
pub struct CohereRemoteOptions {
    pub endpoint: String,
    pub source_language_hint: String,
    pub target_language: String,
    pub glossary_replacements: Vec<GlossaryEntry>,
    pub glossary_terms: Vec<String>,
    pub connect_timeout: Duration,
    pub flush_timeout: Duration,
    pub ping_interval: Duration,
}

impl CohereRemoteOptions {
    pub fn new(endpoint: String, source_hint: &str, target: &str) -> Self {
        let src = source_hint.trim();
        let tgt = target.trim();
        Self {
            endpoint,
            source_language_hint: if src.is_empty() {
                "auto".to_string()
            } else {
                src.to_string()
            },
            target_language: if tgt.is_empty() {
                "ko".to_string()
            } else {
                tgt.to_string()
            },
            glossary_replacements: Vec::new(),
            glossary_terms: Vec::new(),
            connect_timeout: Duration::from_secs(10),
            flush_timeout: Duration::from_secs(5),
            ping_interval: PING_INTERVAL,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CohereServerMessage {
    pub msg_type: String,
    pub code: Option<String>,
    pub sentence_id: Option<String>,
    pub source_text: Option<String>,
    pub source_language: Option<String>,
    pub source_state: Option<String>,
    pub target_text: Option<String>,
    pub translation_state: Option<String>,
    pub message: Option<String>,
}

pub fn build_config_json(source_language: &str, target_language: &str) -> String {
    build_config_json_with_glossary(source_language, target_language, &[], &[])
}

pub fn build_config_json_with_glossary(
    source_language: &str,
    target_language: &str,
    glossary_replacements: &[GlossaryEntry],
    glossary_terms: &[String],
) -> String {
    let src = if source_language.trim().is_empty() {
        "auto"
    } else {
        source_language.trim()
    };
    let tgt = if target_language.trim().is_empty() {
        "ko"
    } else {
        target_language.trim()
    };
    let mut obj = serde_json::Map::new();
    obj.insert("type".into(), json!("config"));
    obj.insert("source_language".into(), json!(src));
    obj.insert("target_language".into(), json!(tgt));
    if !glossary_replacements.is_empty() {
        obj.insert("glossary_replacements".into(), json!(glossary_replacements));
    }
    if !glossary_terms.is_empty() {
        obj.insert("glossary_terms".into(), json!(glossary_terms));
    }
    Value::Object(obj).to_string()
}

pub fn build_glossary_json(replacements: &[GlossaryEntry], terms: &[String]) -> String {
    json!({
        "type": "glossary",
        "replacements": replacements,
        "terms": terms,
    })
    .to_string()
}

pub fn build_flush_json() -> &'static str {
    r#"{"type":"flush"}"#
}

pub fn build_ping_json() -> &'static str {
    r#"{"type":"ping"}"#
}

pub fn parse_server_message(raw: &str) -> Result<CohereServerMessage, serde_json::Error> {
    if raw.trim().is_empty() {
        return Ok(CohereServerMessage {
            msg_type: String::new(),
            code: None,
            sentence_id: None,
            source_text: None,
            source_language: None,
            source_state: None,
            target_text: None,
            translation_state: None,
            message: None,
        });
    }

    let root: Value = serde_json::from_str(raw)?;
    let obj = root
        .as_object()
        .ok_or_else(|| serde::de::Error::custom("Cohere 서버 메시지는 JSON 객체여야 합니다."))?;
    let get_str = |k: &str| -> Option<String> {
        obj.get(k).and_then(|v| v.as_str()).map(str::to_string)
    };
    Ok(CohereServerMessage {
        msg_type: get_str("type")
            .unwrap_or_default()
            .trim()
            .to_ascii_lowercase(),
        code: get_str("code"),
        sentence_id: get_str("sentence_id"),
        source_text: get_str("source_text"),
        source_language: get_str("source_language"),
        source_state: get_str("source_state"),
        target_text: get_str("target_text"),
        translation_state: get_str("translation_state"),
        message: get_str("message"),
    })
}

pub fn cohere_ws_config() -> WebSocketConfig {
    let mut cfg = WebSocketConfig::default();
    cfg.max_message_size = Some(MAX_WS_MESSAGE_BYTES);
    cfg.max_frame_size = Some(MAX_WS_MESSAGE_BYTES);
    cfg
}

type WsSink = SplitSink<WebSocketStream<MaybeTlsStream<TcpStream>>, Message>;

static COHERE_INSTANCE_SEQ: AtomicU64 = AtomicU64::new(0);

pub struct CohereRemoteSpeechProvider {
    options: CohereRemoteOptions,
    secrets: Arc<dyn SecretStore>,
    instance_prefix: String,
    inner: Arc<Mutex<CohereInner>>,
}

struct CohereInner {
    status: EngineStatus,
    stopping: bool,
    sink: Option<Arc<AsyncMutex<WsSink>>>,
    events_tx: Option<mpsc::UnboundedSender<EngineEvent>>,
    open_segments: HashMap<String, CaptionSegment>,
    fallback_seq: u64,
    loop_cancel: Option<CancelToken>,
    recv_task: Option<JoinHandle<()>>,
    ping_task: Option<JoinHandle<()>>,
}

impl CohereRemoteSpeechProvider {
    pub fn new(options: CohereRemoteOptions, secrets: Arc<dyn SecretStore>) -> Self {
        let n = COHERE_INSTANCE_SEQ.fetch_add(1, Ordering::Relaxed) + 1;
        Self {
            options,
            secrets,
            instance_prefix: format!("C{n}-"),
            inner: Arc::new(Mutex::new(CohereInner {
                status: EngineStatus::Stopped,
                stopping: false,
                sink: None,
                events_tx: None,
                open_segments: HashMap::new(),
                fallback_seq: 0,
                loop_cancel: None,
                recv_task: None,
                ping_task: None,
            })),
        }
    }
}

impl SpeechProvider for CohereRemoteSpeechProvider {
    fn name(&self) -> &'static str {
        "Cohere Nano (원격)"
    }

    fn status(&self) -> EngineStatus {
        self.inner
            .lock()
            .map(|s| s.status)
            .unwrap_or(EngineStatus::Stopped)
    }

    fn start(
        &self,
        events_tx: mpsc::UnboundedSender<EngineEvent>,
        ct: CancelToken,
    ) -> BoxFuture<'_, Result<(), String>> {
        let options = self.options.clone();
        let secrets = self.secrets.clone();
        let prefix = self.instance_prefix.clone();
        let inner = self.inner.clone();

        Box::pin(async move {
            if ct.is_cancelled() {
                return Err("취소되었습니다.".to_string());
            }

            {
                let mut guard = inner.lock().map_err(|_| "잠금 오류".to_string())?;
                if !matches!(guard.status, EngineStatus::Stopped | EngineStatus::Faulted) {
                    return Err("Cohere 원격 엔진이 이미 실행 중입니다.".to_string());
                }
                guard.status = EngineStatus::Connecting;
                guard.stopping = false;
                guard.open_segments.clear();
                guard.events_tx = Some(events_tx.clone());
            }

            let fail_start = |msg: &'static str| -> Result<(), String> {
                if let Ok(mut g) = inner.lock() {
                    g.status = EngineStatus::Faulted;
                }
                let _ = events_tx.send(EngineEvent::Status {
                    status: EngineStatus::Faulted,
                    message: Some(msg.to_string()),
                });
                Err(msg.to_string())
            };

            let Ok(parsed_url) = Url::parse(&options.endpoint) else {
                return fail_start(MSG_INVALID_ENDPOINT);
            };
            if !is_allowed_websocket_uri(&parsed_url) {
                return fail_start(MSG_INVALID_ENDPOINT);
            }

            let token = match secrets.get(KEY_REMOTE_SERVER_TOKEN) {
                Ok(Some(t)) if !t.trim().is_empty() => t,
                _ => return fail_start(MSG_MISSING_TOKEN),
            };
            if !is_valid_remote_token(&token) {
                return fail_start(MSG_AUTH_FAILURE);
            }

            let _ = events_tx.send(EngineEvent::Status {
                status: EngineStatus::Connecting,
                message: Some(MSG_CONNECTING.to_string()),
            });

            tracing::info!(
                prefix = %prefix,
                host = %parsed_url.host_str().unwrap_or("?"),
                scheme = %parsed_url.scheme(),
                source_lang = %options.source_language_hint,
                target_lang = %options.target_language,
                "cohere ws connecting"
            );

            let mut request = match options.endpoint.as_str().into_client_request() {
                Ok(r) => r,
                Err(_) => return fail_start(MSG_INVALID_ENDPOINT),
            };
            let auth_header = format!("Bearer {}", token.as_str());
            let Ok(auth_val) = HeaderValue::from_str(&auth_header) else {
                return fail_start(MSG_AUTH_FAILURE);
            };
            request.headers_mut().insert("Authorization", auth_val);

            let ws_stream = tokio::select! {
                _ = ct.cancelled() => {
                    tracing::info!(prefix = %prefix, "cohere ws connect cancelled");
                    if let Ok(mut g) = inner.lock() {
                        g.status = EngineStatus::Stopped;
                    }
                    return Err("취소되었습니다.".to_string());
                }
                res = tokio::time::timeout(
                    options.connect_timeout,
                    connect_async_with_config(request, Some(cohere_ws_config()), false),
                ) => {
                    match res {
                        Ok(Ok((stream, _))) => stream,
                        Ok(Err(WsError::Http(resp))) => {
                            let code = resp.status();
                            tracing::warn!(prefix = %prefix, status = code.as_u16(), "cohere ws handshake rejected");
                            if code == StatusCode::UNAUTHORIZED || code == StatusCode::FORBIDDEN {
                                return fail_start(MSG_AUTH_FAILURE);
                            }
                            if code == StatusCode::TOO_MANY_REQUESTS || code == StatusCode::SERVICE_UNAVAILABLE {
                                return fail_start(MSG_RATE_LIMITED);
                            }
                            return fail_start(MSG_INITIAL_CONNECT_FAILED);
                        }
                        Ok(Err(err)) => {
                            tracing::warn!(prefix = %prefix, error = %err, "cohere ws connect failed");
                            return fail_start(MSG_INITIAL_CONNECT_FAILED);
                        }
                        Err(_) => {
                            tracing::warn!(prefix = %prefix, "cohere ws connect timed out");
                            return fail_start(MSG_INITIAL_CONNECT_FAILED);
                        }
                    }
                }
            };

            let (mut write, mut read) = ws_stream.split();
            let config_json = build_config_json_with_glossary(
                &options.source_language_hint,
                &options.target_language,
                &options.glossary_replacements,
                &options.glossary_terms,
            );
            if write
                .send(Message::Text(config_json.into()))
                .await
                .is_err()
            {
                return fail_start(MSG_INITIAL_CONNECT_FAILED);
            }

            let sink_arc = Arc::new(AsyncMutex::new(write));
            let loop_cancel = CancelToken::new();
            let (actual_flush_tx, actual_flush_rx) = oneshot::channel::<()>();
            let ping_interval = options.ping_interval;

            let ping_sink = sink_arc.clone();
            let ping_cancel = loop_cancel.clone();
            let ping_task = tokio::spawn(async move {
                loop {
                    tokio::select! {
                        _ = ping_cancel.cancelled() => break,
                        _ = tokio::time::sleep(ping_interval) => {
                            let mut s = ping_sink.lock().await;
                            if s.send(Message::Ping(Vec::new().into())).await.is_err() {
                                break;
                            }
                        }
                    }
                }
            });

            let recv_inner = inner.clone();
            let recv_cancel = loop_cancel.clone();
            let recv_events = events_tx.clone();
            let recv_prefix = prefix.clone();
            let recv_task = tokio::spawn(async move {
                let mut flush_tx_opt = Some(actual_flush_tx);
                loop {
                    let msg_opt = tokio::select! {
                        _ = recv_cancel.cancelled() => break,
                        m = read.next() => m,
                    };

                    let Some(msg_res) = msg_opt else {
                        let is_stopping = recv_inner.lock().map(|g| g.stopping).unwrap_or(false);
                        if is_stopping {
                            if let Some(tx) = flush_tx_opt.take() {
                                let _ = tx.send(());
                            }
                        } else {
                            trigger_cohere_fault(&recv_inner, &recv_events, MSG_CONNECTION_LOST);
                        }
                        break;
                    };

                    match msg_res {
                        Ok(Message::Text(txt)) => {
                            let Ok(parsed) = parse_server_message(&txt) else {
                                continue;
                            };
                            match parsed.msg_type.as_str() {
                                "ack" | "pong" => {}
                                "flushed" => {
                                    let is_stopping =
                                        recv_inner.lock().map(|g| g.stopping).unwrap_or(false);
                                    if !is_stopping {
                                        trigger_cohere_fault(
                                            &recv_inner,
                                            &recv_events,
                                            MSG_CONNECTION_LOST,
                                        );
                                    } else if let Some(tx) = flush_tx_opt.take() {
                                        let _ = tx.send(());
                                    }
                                    break;
                                }
                                "error" => {
                                    let is_stopping =
                                        recv_inner.lock().map(|g| g.stopping).unwrap_or(false);
                                    tracing::warn!(prefix = %recv_prefix, is_stopping, "cohere ws server error message received");
                                    if is_stopping {
                                        if let Some(tx) = flush_tx_opt.take() {
                                            let _ = tx.send(());
                                        }
                                    } else {
                                        trigger_cohere_fault(
                                            &recv_inner,
                                            &recv_events,
                                            MSG_SERVER_ERROR,
                                        );
                                    }
                                    break;
                                }
                                "warning" => {
                                    let is_stopping =
                                        recv_inner.lock().map(|g| g.stopping).unwrap_or(false);
                                    if !is_stopping {
                                        let text = parsed
                                            .message
                                            .as_deref()
                                            .map(str::trim)
                                            .filter(|s| !s.is_empty())
                                            .unwrap_or(MSG_SERVER_WARNING)
                                            .to_string();
                                        tracing::warn!(
                                            prefix = %recv_prefix,
                                            code = ?parsed.code,
                                            "cohere ws server warning received"
                                        );
                                        let _ = recv_events.send(EngineEvent::Warning(text));
                                    }
                                }
                                "caption" => {
                                    process_cohere_caption(
                                        &recv_inner,
                                        &recv_events,
                                        &recv_prefix,
                                        parsed,
                                    );
                                }
                                _ => {}
                            }
                        }
                        Ok(Message::Close(frame)) => {
                            let code = frame.as_ref().map(|f| u16::from(f.code));
                            let reason = frame.as_ref().map(|f| f.reason.as_str()).unwrap_or("");
                            let is_stopping = recv_inner.lock().map(|g| g.stopping).unwrap_or(false);
                            tracing::info!(prefix = %recv_prefix, close_code = ?code, reason = ?reason, is_stopping, "cohere ws close frame");
                            if code == Some(RUNTIME_TOKEN_REVOKED_CLOSE_CODE) && !is_stopping {
                                trigger_cohere_fault(&recv_inner, &recv_events, MSG_AUTH_FAILURE);
                            } else if is_stopping {
                                if let Some(tx) = flush_tx_opt.take() {
                                    let _ = tx.send(());
                                }
                            } else {
                                trigger_cohere_fault(&recv_inner, &recv_events, MSG_CONNECTION_LOST);
                            }
                            break;
                        }
                        Ok(Message::Ping(_)) | Ok(Message::Pong(_)) | Ok(Message::Binary(_)) | Ok(Message::Frame(_)) => {}
                        Err(err) => {
                            let is_stopping = recv_inner.lock().map(|g| g.stopping).unwrap_or(false);
                            tracing::warn!(prefix = %recv_prefix, is_stopping, error = %err, "cohere ws recv error");
                            if is_stopping {
                                if let Some(tx) = flush_tx_opt.take() {
                                    let _ = tx.send(());
                                }
                            } else {
                                trigger_cohere_fault(&recv_inner, &recv_events, MSG_CONNECTION_LOST);
                            }
                            break;
                        }
                    }
                }
            });

            let aborted_tasks = {
                let mut guard = inner.lock().map_err(|_| "잠금 오류".to_string())?;
                if guard.stopping {
                    Some((recv_task, ping_task))
                } else {
                    guard.sink = Some(sink_arc);
                    guard.loop_cancel = Some(loop_cancel.clone());
                    guard.recv_task = Some(recv_task);
                    guard.ping_task = Some(ping_task);
                    guard.status = EngineStatus::Running;
                    None
                }
            };
            if let Some((rt, pt)) = aborted_tasks {
                loop_cancel.cancel();
                let _ = rt.await;
                let _ = pt.await;
                return Ok(());
            }
            // Wait: let's keep `actual_flush_rx` cleanly via `Arc<tokio::sync::Notify>` in `CohereInner`!
            // Let's simplify by dropping `actual_flush_rx` here? No! Wait: in `stop()`, waiting on `recv_task` AFTER sending `flush` IS waiting for `"flushed"` or close because `recv_task` breaks immediately upon `"flushed"` or `Close`!
            // Look at `recv_task`: it ONLY breaks on `"flushed"`, `"error"`, `Close`, `None`, or `recv_cancel`!
            // So `tokio::time::timeout(flush_timeout, recv_task)` waits cleanly until `"flushed"` arrives (or closes/errors), and if it times out, `loop_cancel.cancel()` cancels `recv_task`!
            drop(actual_flush_rx);

            tracing::info!(prefix = %prefix, "cohere ws connected and config sent");
            let _ = events_tx.send(EngineEvent::Status {
                status: EngineStatus::Running,
                message: None,
            });
            Ok(())
        })
    }

    fn send_audio(&self, chunk: AudioChunk) -> BoxFuture<'_, Result<(), String>> {
        let inner = self.inner.clone();
        Box::pin(async move {
            if chunk.data.is_empty() {
                return Ok(());
            }
            let (sink, events_tx) = {
                let Ok(guard) = inner.lock() else {
                    return Ok(());
                };
                if guard.stopping || guard.status != EngineStatus::Running {
                    return Ok(());
                }
                (guard.sink.clone(), guard.events_tx.clone())
            };
            let Some(sink_arc) = sink else {
                return Ok(());
            };
            let send_res = {
                let mut s = sink_arc.lock().await;
                s.send(Message::Binary(chunk.data.into())).await
            };
            if send_res.is_err() {
                if let Some(tx) = events_tx {
                    let is_stopping = inner.lock().map(|g| g.stopping).unwrap_or(false);
                    if !is_stopping {
                        trigger_cohere_fault(&inner, &tx, MSG_SEND_FAILED);
                    }
                }
            }
            Ok(())
        })
    }

    fn stop(&self) -> BoxFuture<'_, ()> {
        let inner = self.inner.clone();
        let flush_timeout = self.options.flush_timeout;
        Box::pin(async move {
            let (sink, loop_cancel, recv_task, ping_task, events_tx) = {
                let Ok(mut guard) = inner.lock() else {
                    return;
                };
                guard.stopping = true;
                (
                    guard.sink.take(),
                    guard.loop_cancel.take(),
                    guard.recv_task.take(),
                    guard.ping_task.take(),
                    guard.events_tx.clone(),
                )
            };

            let mut flush_sent = false;
            if let Some(sink_arc) = &sink {
                let mut s = sink_arc.lock().await;
                if s.send(Message::Text(build_flush_json().into())).await.is_ok() {
                    flush_sent = true;
                }
            }

            if let Some(rt) = recv_task {
                if flush_sent {
                    let mut rt = rt;
                    tokio::select! {
                        _ = &mut rt => {}
                        _ = tokio::time::sleep(flush_timeout) => {
                            tracing::warn!(timeout_ms = flush_timeout.as_millis() as u64, "cohere ws flush timed out; forcing close");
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
            if let Some(pt) = ping_task {
                let _ = pt.await;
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
                flush_open_segments(&inner, tx);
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

    fn update_glossary(
        &self,
        entries: Vec<GlossaryEntry>,
        terms: Vec<String>,
    ) -> BoxFuture<'_, ()> {
        let inner = self.inner.clone();
        Box::pin(async move {
            let sink = {
                let Ok(guard) = inner.lock() else {
                    return;
                };
                if guard.stopping || guard.status != EngineStatus::Running {
                    return;
                }
                guard.sink.clone()
            };
            if let Some(sink_arc) = sink {
                let payload = build_glossary_json(&entries, &terms);
                let mut s = sink_arc.lock().await;
                if let Err(err) = s.send(Message::Text(payload.into())).await {
                    tracing::warn!(error = %err, "cohere ws glossary update send failed");
                } else {
                    tracing::info!(
                        replacements = entries.len(),
                        terms = terms.len(),
                        "cohere ws glossary updated"
                    );
                }
            }
        })
    }
}

fn process_cohere_caption(
    inner: &Arc<Mutex<CohereInner>>,
    events_tx: &mpsc::UnboundedSender<EngineEvent>,
    prefix: &str,
    msg: CohereServerMessage,
) {
    let source_state = match msg
        .source_state
        .as_deref()
        .map(|s| s.trim().to_ascii_lowercase())
        .as_deref()
    {
        Some("final") => CaptionState::Final,
        Some("interrupted") => CaptionState::Interrupted,
        _ => CaptionState::Partial,
    };
    let translation_state = match msg
        .translation_state
        .as_deref()
        .map(|s| s.trim().to_ascii_lowercase())
        .as_deref()
    {
        Some("pending") => TranslationState::Pending,
        Some("partial") => TranslationState::Partial,
        Some("final") => TranslationState::Final,
        Some("interrupted") => TranslationState::Interrupted,
        _ => TranslationState::NotProvided,
    };
    let target_text = match translation_state {
        TranslationState::NotProvided | TranslationState::Pending => None,
        TranslationState::Partial | TranslationState::Final => {
            Some(msg.target_text.unwrap_or_default())
        }
        TranslationState::Interrupted => msg.target_text,
    };
    let source_language = msg
        .source_language
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(|s| s.to_ascii_lowercase());

    let seg = {
        let Ok(mut guard) = inner.lock() else {
            return;
        };
        if guard.status == EngineStatus::Faulted {
            return;
        }
        let raw_id = msg
            .sentence_id
            .as_deref()
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(str::to_string)
            .unwrap_or_else(|| {
                guard.fallback_seq += 1;
                format!("U-{}", guard.fallback_seq)
            });
        let sentence_id = format!("{prefix}{raw_id}");
        let seg = CaptionSegment {
            sentence_id: sentence_id.clone(),
            source_text: msg.source_text.unwrap_or_default(),
            source_state,
            updated_at: Utc::now(),
            target_text,
            translation_state,
            source_language,
            engine_name: Some("Cohere Nano (원격)".to_string()),
            audio_start: None,
            audio_end: None,
        };
        if seg.source_state == CaptionState::Partial
            || matches!(
                seg.translation_state,
                TranslationState::Pending | TranslationState::Partial
            )
        {
            guard.open_segments.insert(sentence_id, seg.clone());
        } else {
            guard.open_segments.remove(&sentence_id);
        }
        seg
    };

    let _ = events_tx.send(EngineEvent::Caption(CaptionUpdate::upsert(vec![seg])));
}

fn flush_open_segments(
    inner: &Arc<Mutex<CohereInner>>,
    events_tx: &mpsc::UnboundedSender<EngineEvent>,
) {
    let interrupted: Vec<CaptionSegment> = {
        let Ok(mut guard) = inner.lock() else {
            return;
        };
        if guard.open_segments.is_empty() {
            return;
        }
        let now = Utc::now();
        guard
            .open_segments
            .drain()
            .map(|(_, mut seg)| {
                if seg.source_state == CaptionState::Partial {
                    seg.source_state = CaptionState::Interrupted;
                }
                if matches!(
                    seg.translation_state,
                    TranslationState::Pending | TranslationState::Partial
                ) {
                    seg.translation_state = TranslationState::Interrupted;
                }
                seg.updated_at = now;
                seg
            })
            .collect()
    };

    if !interrupted.is_empty() {
        let _ = events_tx.send(EngineEvent::Caption(CaptionUpdate::upsert(interrupted)));
    }
}

fn trigger_cohere_fault(
    inner: &Arc<Mutex<CohereInner>>,
    events_tx: &mpsc::UnboundedSender<EngineEvent>,
    message: &'static str,
) {
    let loop_cancel = {
        let Ok(mut guard) = inner.lock() else {
            return;
        };
        if guard.stopping || guard.status == EngineStatus::Faulted {
            return;
        }
        guard.status = EngineStatus::Faulted;
        guard.sink = None;
        guard.loop_cancel.take()
    };
    if let Some(c) = loop_cancel {
        c.cancel();
    }
    flush_open_segments(inner, events_tx);
    let _ = events_tx.send(EngineEvent::Status {
        status: EngineStatus::Faulted,
        message: Some(message.to_string()),
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::secrets::InMemorySecretStore;
    use tokio::net::TcpListener;
    use tokio_tungstenite::accept_hdr_async;
    use tokio_tungstenite::tungstenite::handshake::server::{Request, Response};

    #[test]
    fn cohere_ws_config_enforces_1_mib_limit() {
        let cfg = cohere_ws_config();
        assert_eq!(cfg.max_message_size, Some(1024 * 1024));
        assert_eq!(cfg.max_frame_size, Some(1024 * 1024));
    }

    #[test]
    fn cohere_glossary_config_and_live_update_json_match_server_contract() {
        let entries = vec![GlossaryEntry {
            wrong: "실팩스".to_string(),
            correct: "Silfex".to_string(),
        }];
        let terms = vec!["Silfex".to_string(), "CVD".to_string()];

        let cfg_empty: Value =
            serde_json::from_str(&build_config_json_with_glossary("en", "ko", &[], &[])).unwrap();
        assert_eq!(cfg_empty["type"], "config");
        assert!(cfg_empty.get("glossary_replacements").is_none());
        assert!(cfg_empty.get("glossary_terms").is_none());

        let cfg_with: Value =
            serde_json::from_str(&build_config_json_with_glossary("en", "ko", &entries, &terms))
                .unwrap();
        assert_eq!(cfg_with["type"], "config");
        assert_eq!(cfg_with["glossary_replacements"][0]["wrong"], "실팩스");
        assert_eq!(cfg_with["glossary_replacements"][0]["correct"], "Silfex");
        assert_eq!(cfg_with["glossary_terms"], json!(["Silfex", "CVD"]));

        let live: Value = serde_json::from_str(&build_glossary_json(&entries, &terms)).unwrap();
        assert_eq!(live["type"], "glossary");
        assert_eq!(live["replacements"][0]["wrong"], "실팩스");
        assert_eq!(live["replacements"][0]["correct"], "Silfex");
        assert_eq!(live["terms"], json!(["Silfex", "CVD"]));
    }

    #[tokio::test]
    async fn cohere_mock_ws_auth_config_binary_ping_caption_and_flush() {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();

        let server = tokio::spawn(async move {
            let (stream, _) = listener.accept().await.unwrap();
            let ws = accept_hdr_async(stream, |req: &Request, resp: Response| {
                let auth = req
                    .headers()
                    .get("Authorization")
                    .and_then(|v| v.to_str().ok());
                assert_eq!(auth, Some("Bearer test-token-123"));
                Ok(resp)
            })
            .await
            .unwrap();
            let (mut write, mut read) = ws.split();

            // 1. config JSON 수신
            let first = read.next().await.unwrap().unwrap();
            assert_eq!(
                first.into_text().unwrap().as_str(),
                r#"{"source_language":"en","target_language":"ko","type":"config"}"#
            );

            // 2. 캡션 전송
            write
                .send(Message::Text(
                    r#"{"type":"caption","sentence_id":"1","source_text":"Hello","source_state":"final","target_text":"안녕","translation_state":"final","source_language":"en"}"#.into(),
                ))
                .await
                .unwrap();

            // 3. 바이너리 오디오 + Ping + flush 수신 확인
            let mut got_bin = false;
            let mut got_ping = false;
            let mut got_flush = false;
            while let Some(Ok(msg)) = read.next().await {
                match msg {
                    Message::Binary(b) => {
                        assert_eq!(&b[..], &[1u8, 2, 3, 4]);
                        got_bin = true;
                    }
                    Message::Ping(_) => {
                        got_ping = true;
                    }
                    Message::Text(t) if t.as_str() == r#"{"type":"flush"}"# => {
                        got_flush = true;
                        write
                            .send(Message::Text(r#"{"type":"flushed"}"#.into()))
                            .await
                            .unwrap();
                        break;
                    }
                    _ => {}
                }
            }
            assert!(got_bin && got_ping && got_flush);
        });

        let secrets = Arc::new(InMemorySecretStore::new());
        secrets.set(KEY_REMOTE_SERVER_TOKEN, "test-token-123").unwrap();
        let mut opts = CohereRemoteOptions::new(
            format!("ws://127.0.0.1:{}/ws/transcribe", addr.port()),
            "en",
            "ko",
        );
        opts.ping_interval = Duration::from_millis(50);

        let provider = CohereRemoteSpeechProvider::new(opts, secrets);
        let (tx, mut rx) = mpsc::unbounded_channel();
        provider.start(tx, CancelToken::new()).await.unwrap();

        provider
            .send_audio(AudioChunk {
                sequence: 1,
                captured_at: Duration::from_millis(0),
                data: vec![1, 2, 3, 4],
            })
            .await
            .unwrap();

        let mut got_caption = false;
        while let Ok(Some(ev)) = tokio::time::timeout(Duration::from_secs(2), rx.recv()).await {
            if let EngineEvent::Caption(u) = ev {
                assert_eq!(u.segments[0].source_text, "Hello");
                assert_eq!(u.segments[0].target_text.as_deref(), Some("안녕"));
                got_caption = true;
                break;
            }
        }
        assert!(got_caption);

        // 30초 Ping 주기 검증 (테스트에서는 50ms)
        tokio::time::sleep(Duration::from_millis(80)).await;

        provider.stop().await;
        assert_eq!(provider.status(), EngineStatus::Stopped);
        server.await.unwrap();
    }

    #[tokio::test]
    async fn cohere_handles_http_401_and_close_4001() {
        // HTTP 401 테스트
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();
        tokio::spawn(async move {
            let (mut stream, _) = listener.accept().await.unwrap();
            use tokio::io::{AsyncReadExt, AsyncWriteExt};
            let mut buf = [0u8; 1024];
            let _ = stream.read(&mut buf).await;
            let _ = stream
                .write_all(b"HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\n\r\n")
                .await;
        });

        let secrets = Arc::new(InMemorySecretStore::new());
        secrets.set(KEY_REMOTE_SERVER_TOKEN, "bad-token").unwrap();
        let opts = CohereRemoteOptions::new(
            format!("ws://127.0.0.1:{}/ws/transcribe", addr.port()),
            "en",
            "ko",
        );
        let provider = CohereRemoteSpeechProvider::new(opts, secrets.clone());
        let (tx, _rx) = mpsc::unbounded_channel();
        let err = provider.start(tx, CancelToken::new()).await.unwrap_err();
        assert_eq!(err, MSG_AUTH_FAILURE);

        // Close 4001 런타임 토큰 폐기 테스트
        let listener2 = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr2 = listener2.local_addr().unwrap();
        tokio::spawn(async move {
            let (stream, _) = listener2.accept().await.unwrap();
            let mut ws = tokio_tungstenite::accept_async(stream).await.unwrap();
            let _ = ws.next().await; // config
            let _ = ws
                .send(Message::Close(Some(CloseFrame {
                    code: CloseCode::from(4001u16),
                    reason: "revoked".into(),
                })))
                .await;
        });

        let opts2 = CohereRemoteOptions::new(
            format!("ws://127.0.0.1:{}/ws/transcribe", addr2.port()),
            "en",
            "ko",
        );
        let p2 = CohereRemoteSpeechProvider::new(opts2, secrets);
        let (tx2, mut rx2) = mpsc::unbounded_channel();
        p2.start(tx2, CancelToken::new()).await.unwrap();
        let mut saw_auth_fault = false;
        while let Ok(Some(ev)) = tokio::time::timeout(Duration::from_secs(2), rx2.recv()).await {
            if let EngineEvent::Status {
                status: EngineStatus::Faulted,
                message,
            } = ev
            {
                assert_eq!(message.as_deref(), Some(MSG_AUTH_FAILURE));
                saw_auth_fault = true;
                break;
            }
        }
        assert!(saw_auth_fault);

        // HTTP 429 / 503 레이트 리미트 테스트
        for status_line in [
            "HTTP/1.1 429 Too Many Requests\r\nContent-Length: 0\r\n\r\n",
            "HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\n\r\n",
        ] {
            let l_rl = TcpListener::bind("127.0.0.1:0").await.unwrap();
            let a_rl = l_rl.local_addr().unwrap();
            tokio::spawn(async move {
                let (mut stream, _) = l_rl.accept().await.unwrap();
                use tokio::io::{AsyncReadExt, AsyncWriteExt};
                let mut buf = [0u8; 1024];
                let _ = stream.read(&mut buf).await;
                let _ = stream.write_all(status_line.as_bytes()).await;
            });
            let secrets_rl = Arc::new(InMemorySecretStore::new());
            secrets_rl.set(KEY_REMOTE_SERVER_TOKEN, "valid-tok").unwrap();
            let p_rl = CohereRemoteSpeechProvider::new(
                CohereRemoteOptions::new(
                    format!("ws://127.0.0.1:{}/ws/transcribe", a_rl.port()),
                    "en",
                    "ko",
                ),
                secrets_rl,
            );
            let (tx_rl, _rx_rl) = mpsc::unbounded_channel();
            assert_eq!(
                p_rl.start(tx_rl, CancelToken::new()).await.unwrap_err(),
                MSG_RATE_LIMITED
            );
        }
    }

    #[tokio::test]
    async fn cohere_handles_non_fatal_silence_warning() {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();
        let srv = tokio::spawn(async move {
            let (stream, _) = listener.accept().await.unwrap();
            let mut ws = tokio_tungstenite::accept_async(stream).await.unwrap();
            let _ = ws.next().await; // config
            let _ = ws
                .send(Message::Text(r#"{"type":"ack"}"#.into()))
                .await;
            let _ = ws
                .send(Message::Text(
                    r#"{"type":"warning","code":"silence_timeout","silent_sec":300,"message":"5분 동안 음성이 감지되지 않았습니다."}"#.into(),
                ))
                .await;
            while let Some(Ok(msg)) = ws.next().await {
                if let Message::Text(t) = msg {
                    if t.contains("flush") {
                        let _ = ws.send(Message::Text(r#"{"type":"flushed"}"#.into())).await;
                        break;
                    }
                }
            }
        });

        let secrets = Arc::new(InMemorySecretStore::new());
        secrets.set(KEY_REMOTE_SERVER_TOKEN, "valid-tok").unwrap();
        let opts = CohereRemoteOptions::new(
            format!("ws://127.0.0.1:{}/ws/transcribe", addr.port()),
            "en",
            "ko",
        );
        let provider = CohereRemoteSpeechProvider::new(opts, secrets);
        let (tx, mut rx) = mpsc::unbounded_channel();
        provider.start(tx, CancelToken::new()).await.unwrap();

        let mut saw_warning = false;
        while let Ok(Some(ev)) = tokio::time::timeout(Duration::from_secs(2), rx.recv()).await {
            if let EngineEvent::Warning(msg) = ev {
                assert!(msg.contains("5분 동안 음성이 감지되지 않았습니다."));
                saw_warning = true;
                break;
            }
        }
        assert!(saw_warning);
        assert_eq!(provider.status(), EngineStatus::Running);

        provider.stop().await;
        assert_eq!(provider.status(), EngineStatus::Stopped);
        srv.await.unwrap();
    }
}
