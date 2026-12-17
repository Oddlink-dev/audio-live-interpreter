use std::sync::atomic::{AtomicBool, AtomicI64, AtomicU32, AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use tokio::sync::{mpsc, Mutex as AsyncMutex};
use tokio::task::JoinHandle;
use wasapi::WaveFormat;

use crate::audio::devices::{
    AudioPaths, DeviceChange, DeviceChangeAction, DeviceChangeRules, OutputModeRules, PathAction,
};
use crate::audio::recorder::{Mp3Recorder, RecorderSink};
use crate::audio::wasapi_io::{CaptureStartError, ComAudioWorker, PlaybackRing};
use crate::audio::{
    AudioChunk, AudioFormat, BoundedAudioQueue, EngineFormatConverter, ENGINE_QUEUE_CAPACITY,
};
use crate::captions::CaptionUpdate;
use crate::engines::cohere::{CohereRemoteOptions, CohereRemoteSpeechProvider};
use crate::engines::fake::FakeSpeechProvider;
use crate::engines::soniox::{build_language_hints, SonioxOptions, SonioxSpeechProvider};
use crate::engines::{
    CancelToken, EngineEvent, EngineIds, EngineNoticeMapper, EngineTransmission, SpeechProvider,
};
use crate::glossary::build_effective_hint_terms;
use crate::ipc::{AudioDevicesDto, CablePromptDto, EngineStatus, OutputMode, TelemetryDto};
use crate::secrets::SecretStore;
use crate::settings::AppSettings;
use crate::validation::try_normalize_websocket_url;

pub struct AudioNotices;

impl AudioNotices {
    pub const CAPTURE_OPEN_FAILED: &'static str =
        "캡처 장치를 열 수 없습니다 — [설정]에서 장치를 선택하세요.";
    pub const RENDER_OPEN_FAILED: &'static str =
        "재생 장치를 열 수 없습니다 — [설정]에서 장치를 선택하세요. 자막 처리는 계속됩니다.";
    pub const CAPTURE_LOST: &'static str =
        "캡처 장치가 분리되었습니다. 다시 연결하면 자동으로 재개합니다. 다른 장치는 [설정]에서 선택하세요.";
    pub const RENDER_LOST: &'static str =
        "재생 장치가 분리되었습니다. 자막 처리는 계속됩니다.";
    pub const ENGINE_START_CANCELLED: &'static str =
        "엔진 시작이 취소되었거나 시간 안에 끝나지 않았습니다 — 다시 시작하세요.";
    pub const DEVICE_RECOVERED: &'static str = "장치가 복구되었습니다.";
    pub const ENGINE_FAULTED: &'static str =
        "엔진 오류로 자막 처리를 멈췄습니다 — 통역을 중지 후 다시 시작하세요. 원음 재생은 영향 없습니다.";
    pub const ENGINE_QUEUE_SATURATED: &'static str =
        "오디오 버퍼 포화 — 엔진 처리가 늦어 오래된 오디오를 버렸습니다(원음 재생은 영향 없음). 계속되면 통역을 중지 후 다시 시작하세요.";
    pub const PLAYBACK_BUFFER_SATURATED: &'static str =
        "재생 버퍼 포화 — 출력 장치가 입력을 따라가지 못해 일부 원음을 버렸습니다. 계속되면 [설정]에서 재생 장치를 다시 선택하세요.";
    pub const CAPTURE_SILENT_TIMEOUT: &'static str =
        "캡처 장치에서 오디오가 들어오지 않습니다 — 장치 연결을 확인하세요.";
    pub const SAVED_DEVICE_MISSING: &'static str =
        "저장된 장치를 찾을 수 없습니다 — 다시 선택하세요.";
}

const NO_LATENCY: i64 = i64::MIN;
const ENGINE_START_TIMEOUT: Duration = Duration::from_secs(15);
const ENGINE_STOP_TIMEOUT: Duration = Duration::from_secs(8);
const PUMP_DISPOSE_TIMEOUT: Duration = Duration::from_secs(3);

#[derive(Debug, Clone)]
pub enum SessionEvent {
    Caption(CaptionUpdate),
    EngineStopped,
    Notice(String),
}

/// VB-CABLE 전환 시 설정이 `None`("(시스템 기본)")이어도 캡처는 가상 케이블 출력(`CABLE Output`),
/// 재생은 원래 스피커로 분리 라우팅해 하울링 루프를 차단한다.
pub fn resolve_effective_capture_id<'a>(
    configured: Option<&'a str>,
    capture_override: Option<&'a str>,
) -> Option<&'a str> {
    configured.or(capture_override)
}

pub fn resolve_effective_render_id<'a>(
    configured: Option<&'a str>,
    render_override: Option<&'a str>,
) -> Option<&'a str> {
    configured.or(render_override)
}

struct LiveStats {
    running: AtomicBool,
    mode: Mutex<OutputMode>,
    active_paths: Mutex<AudioPaths>,
    capture_name: Mutex<Option<String>>,
    render_name: Mutex<Option<String>>,
    engine_id: Mutex<Option<String>>,
    engine_name: Mutex<Option<String>>,
    engine_status: Mutex<EngineStatus>,
    input_peak_bits: Arc<AtomicU32>,
    sent_total: AtomicU64,
    dropped_total: AtomicU64,
    playback_overflows: Arc<AtomicU64>,
    last_final_latency_ms: AtomicI64,
    last_dropped_noticed: AtomicU64,
    last_overflow_noticed: AtomicU64,
    engine_busy: AtomicBool,
}

impl LiveStats {
    fn new(mode: OutputMode) -> Self {
        Self {
            running: AtomicBool::new(false),
            mode: Mutex::new(mode),
            active_paths: Mutex::new(AudioPaths::NONE),
            capture_name: Mutex::new(None),
            render_name: Mutex::new(None),
            engine_id: Mutex::new(None),
            engine_name: Mutex::new(None),
            engine_status: Mutex::new(EngineStatus::Stopped),
            input_peak_bits: Arc::new(AtomicU32::new(0)),
            sent_total: AtomicU64::new(0),
            dropped_total: AtomicU64::new(0),
            playback_overflows: Arc::new(AtomicU64::new(0)),
            last_final_latency_ms: AtomicI64::new(NO_LATENCY),
            last_dropped_noticed: AtomicU64::new(0),
            last_overflow_noticed: AtomicU64::new(0),
            engine_busy: AtomicBool::new(false),
        }
    }
}

struct EnginePump {
    queue: Arc<BoundedAudioQueue>,
    cancel: CancelToken,
    task: Option<JoinHandle<()>>,
    sent_bytes: Arc<AtomicU64>,
}

impl EnginePump {
    fn start(
        queue: Arc<BoundedAudioQueue>,
        provider: Arc<dyn SpeechProvider>,
        source_format: AudioFormat,
        on_fault: impl FnOnce() + Send + 'static,
    ) -> Self {
        let cancel = CancelToken::new();
        let sent_bytes = Arc::new(AtomicU64::new(0));
        let q_clone = queue.clone();
        let c_clone = cancel.clone();
        let sent_clone = sent_bytes.clone();

        let task = tokio::spawn(async move {
            let Ok(mut converter) = EngineFormatConverter::new(source_format) else {
                on_fault();
                return;
            };

            loop {
                let chunk_opt = tokio::select! {
                    _ = c_clone.cancelled() => break,
                    item = q_clone.read_next() => item,
                };
                let Some(chunk) = chunk_opt else {
                    break;
                };
                if c_clone.is_cancelled() {
                    break;
                }
                let converted = converter.convert(&chunk.data);
                if converted.is_empty() {
                    continue;
                }
                let byte_len = converted.len() as u64;
                let out_chunk = AudioChunk {
                    sequence: chunk.sequence,
                    captured_at: chunk.captured_at,
                    data: converted,
                };
                if provider.send_audio(out_chunk).await.is_err() {
                    on_fault();
                    return;
                }
                sent_clone.fetch_add(byte_len, Ordering::Relaxed);
            }
        });

        Self {
            queue,
            cancel,
            task: Some(task),
            sent_bytes,
        }
    }

    async fn dispose(mut self) -> u64 {
        self.cancel.cancel();
        self.queue.close();
        if let Some(t) = self.task.take() {
            let _ = tokio::time::timeout(PUMP_DISPOSE_TIMEOUT, t).await;
        }
        self.sent_bytes.load(Ordering::Relaxed)
    }
}

struct SessionState {
    mode: OutputMode,
    active: AudioPaths,
    running: bool,
    engine_blocked: bool,
    quiet_reconcile: bool,
    stale_dependents: bool,
    configured_capture_id: Option<String>,
    configured_render_id: Option<String>,
    capture_override_id: Option<String>,
    render_override_id: Option<String>,
    active_capture_id: Option<String>,
    active_render_id: Option<String>,
    capture_format: Option<AudioFormat>,
    capture_wave_format: Option<WaveFormat>,
    playback_format: Option<AudioFormat>,
    pump_format: Option<AudioFormat>,
    engine_id: Option<String>,
    provider: Option<Arc<dyn SpeechProvider>>,
    pump: Option<EnginePump>,
    active_queue: Option<Arc<BoundedAudioQueue>>,
    provider_events_task: Option<JoinHandle<()>>,
    last_engine_message: Option<String>,
    reconnecting: bool,
    last_capture_recovery: Option<Instant>,
    settings_snapshot: AppSettings,
    recorder: Option<Mp3Recorder>,
}

pub struct AudioSession {
    worker: Arc<ComAudioWorker>,
    secrets: Arc<dyn SecretStore>,
    session_gate: Arc<AsyncMutex<()>>,
    session_clock: Instant,
    stop_requested: AtomicUsize,
    engine_start_cancel: Mutex<Option<CancelToken>>,
    capture_gen: Arc<AtomicU64>,
    playback_gen: Arc<AtomicU64>,
    engine_gen: Arc<AtomicU64>,
    engine_queue_slot: Arc<Mutex<Option<Arc<BoundedAudioQueue>>>>,
    playback_ring_slot: Arc<Mutex<Option<PlaybackRing>>>,
    recorder_sink_slot: Arc<Mutex<Option<RecorderSink>>>,
    capture_fault_tx: mpsc::UnboundedSender<u64>,
    playback_fault_tx: mpsc::UnboundedSender<u64>,
    engine_fault_tx: mpsc::UnboundedSender<u64>,
    events_tx: mpsc::UnboundedSender<SessionEvent>,
    stats: Arc<LiveStats>,
    state: Arc<Mutex<SessionState>>,
}

impl AudioSession {
    #[allow(clippy::type_complexity)]
    pub fn new(
        worker: Arc<ComAudioWorker>,
        secrets: Arc<dyn SecretStore>,
        initial_settings: AppSettings,
        events_tx: mpsc::UnboundedSender<SessionEvent>,
    ) -> (
        Arc<Self>,
        mpsc::UnboundedReceiver<u64>,
        mpsc::UnboundedReceiver<u64>,
        mpsc::UnboundedReceiver<u64>,
    ) {
        let (cap_tx, cap_rx) = mpsc::unbounded_channel();
        let (pb_tx, pb_rx) = mpsc::unbounded_channel();
        let (eng_tx, eng_rx) = mpsc::unbounded_channel();
        let initial_mode = initial_settings.output_mode;

        let session = Arc::new(Self {
            worker,
            secrets,
            session_gate: Arc::new(AsyncMutex::new(())),
            session_clock: Instant::now(),
            stop_requested: AtomicUsize::new(0),
            engine_start_cancel: Mutex::new(None),
            capture_gen: Arc::new(AtomicU64::new(0)),
            playback_gen: Arc::new(AtomicU64::new(0)),
            engine_gen: Arc::new(AtomicU64::new(0)),
            engine_queue_slot: Arc::new(Mutex::new(None)),
            playback_ring_slot: Arc::new(Mutex::new(None)),
            recorder_sink_slot: Arc::new(Mutex::new(None)),
            capture_fault_tx: cap_tx,
            playback_fault_tx: pb_tx,
            engine_fault_tx: eng_tx,
            events_tx,
            stats: Arc::new(LiveStats::new(initial_mode)),
            state: Arc::new(Mutex::new(SessionState {
                mode: initial_mode,
                active: AudioPaths::NONE,
                running: false,
                engine_blocked: false,
                quiet_reconcile: false,
                stale_dependents: false,
                configured_capture_id: initial_settings.capture_device_id.clone(),
                configured_render_id: initial_settings.render_device_id.clone(),
                capture_override_id: None,
                render_override_id: None,
                active_capture_id: None,
                active_render_id: None,
                capture_format: None,
                capture_wave_format: None,
                playback_format: None,
                pump_format: None,
                engine_id: Some(initial_settings.engine_id.clone()),
                provider: None,
                pump: None,
                active_queue: None,
                provider_events_task: None,
                last_engine_message: None,
                reconnecting: false,
                last_capture_recovery: None,
                settings_snapshot: initial_settings,
                recorder: None,
            })),
        });

        (session, cap_rx, pb_rx, eng_rx)
    }

    pub fn spawn_fault_listeners(
        self: &Arc<Self>,
        mut cap_rx: mpsc::UnboundedReceiver<u64>,
        mut pb_rx: mpsc::UnboundedReceiver<u64>,
        mut eng_rx: mpsc::UnboundedReceiver<u64>,
    ) {
        let s1 = self.clone();
        tokio::spawn(async move {
            while let Some(gen) = cap_rx.recv().await {
                s1.handle_capture_faulted(gen).await;
            }
        });
        let s2 = self.clone();
        tokio::spawn(async move {
            while let Some(gen) = pb_rx.recv().await {
                s2.handle_playback_faulted(gen).await;
            }
        });
        let s3 = self.clone();
        tokio::spawn(async move {
            while let Some(gen) = eng_rx.recv().await {
                s3.handle_engine_faulted(gen).await;
            }
        });
    }

    pub fn session_gate(&self) -> &Arc<AsyncMutex<()>> {
        &self.session_gate
    }

    pub fn is_running(&self) -> bool {
        self.stats.running.load(Ordering::Acquire)
    }

    pub fn is_engine_busy(&self) -> bool {
        self.stats.engine_busy.load(Ordering::Acquire)
    }

    pub fn is_busy(&self) -> bool {
        self.is_running() || self.is_engine_busy() || self.stop_requested.load(Ordering::Acquire) > 0
    }

    pub async fn list_devices(&self) -> AudioDevicesDto {
        self.worker.list_devices().await
    }

    pub async fn check_cable_prompt(&self) -> CablePromptDto {
        self.worker.check_cable_prompt().await
    }

    pub async fn switch_to_cable(&self) -> Result<(), String> {
        let _gate = self.session_gate.lock().await;
        let (cap_ovr, ren_ovr) = self.worker.switch_to_cable().await?;
        let active = {
            let mut g = self.state.lock().map_err(|_| "잠금 오류".to_string())?;
            g.capture_override_id = cap_ovr;
            g.render_override_id = ren_ovr;
            g.active
        };
        if !active.is_empty() {
            let plan = OutputModeRules::plan(active, AudioPaths::NONE);
            self.run_plan(&plan).await;
        }
        self.reconcile(true).await;
        Ok(())
    }

    /// 부팅 직후 등 통역 중지 상태에서 출력 모드(`Both`/`SpeakerOnly`)에 맞는 패스스루를 동기화한다.
    pub async fn sync_idle_passthrough(&self, quiet: bool) {
        let _gate = self.session_gate.lock().await;
        self.reconcile(quiet).await;
    }

    pub async fn restore_pending_output(&self) -> Result<bool, String> {
        let restored = self.worker.restore_pending().await?;
        if let Ok(mut g) = self.state.lock() {
            g.capture_override_id = None;
            g.render_override_id = None;
        }
        Ok(restored)
    }

    pub fn get_telemetry(&self, selected_engine_id: &str, remote_url: &str) -> TelemetryDto {
        let running = self.stats.running.load(Ordering::Acquire);
        let mode = self
            .stats
            .mode
            .lock()
            .map(|m| *m)
            .unwrap_or(OutputMode::CaptionOnly);
        let active = self
            .stats
            .active_paths
            .lock()
            .map(|a| *a)
            .unwrap_or(AudioPaths::NONE);
        let capture_name = self.stats.capture_name.lock().ok().and_then(|c| c.clone());
        let render_name = self.stats.render_name.lock().ok().and_then(|r| r.clone());
        let engine_name = self.stats.engine_name.lock().ok().and_then(|e| e.clone());
        let engine_id = if engine_name.is_some() {
            self.stats.engine_id.lock().ok().and_then(|e| e.clone())
        } else {
            None
        };
        let engine_status = self
            .stats
            .engine_status
            .lock()
            .map(|s| *s)
            .unwrap_or(EngineStatus::Stopped);
        let input_peak = if running || active.has(AudioPaths::CAPTURE) {
            f32::from_bits(self.stats.input_peak_bits.load(Ordering::Relaxed)).clamp(0.0, 1.0)
        } else {
            0.0
        };

        let (queue_len, live_dropped, live_sent, recording, recording_elapsed_sec) = self
            .state
            .lock()
            .ok()
            .map(|g| {
                let q_len = g.active_queue.as_ref().map(|q| q.len()).unwrap_or(0);
                let q_drop = g
                    .active_queue
                    .as_ref()
                    .map(|q| q.dropped_count())
                    .unwrap_or(0);
                let p_sent = g
                    .pump
                    .as_ref()
                    .map(|p| p.sent_bytes.load(Ordering::Relaxed))
                    .unwrap_or(0);
                let (rec_active, rec_elapsed) = g
                    .recorder
                    .as_ref()
                    .map(|r| (r.is_recording(), r.elapsed_sec()))
                    .unwrap_or((false, 0));
                (q_len, q_drop, p_sent, rec_active, rec_elapsed)
            })
            .unwrap_or((0, 0, 0, false, 0));

        let dropped_chunks = self.stats.dropped_total.load(Ordering::Relaxed) + live_dropped;
        let sent_bytes = self.stats.sent_total.load(Ordering::Relaxed) + live_sent;
        let playback_overflows = self.stats.playback_overflows.load(Ordering::Relaxed);

        let prev_drop = self
            .stats
            .last_dropped_noticed
            .swap(dropped_chunks, Ordering::Relaxed);
        if dropped_chunks > prev_drop {
            let _ = self
                .events_tx
                .send(SessionEvent::Notice(AudioNotices::ENGINE_QUEUE_SATURATED.to_string()));
        }
        let prev_ov = self
            .stats
            .last_overflow_noticed
            .swap(playback_overflows, Ordering::Relaxed);
        if playback_overflows > prev_ov {
            let _ = self.events_tx.send(SessionEvent::Notice(
                AudioNotices::PLAYBACK_BUFFER_SATURATED.to_string(),
            ));
        }

        let latency_raw = self.stats.last_final_latency_ms.load(Ordering::Relaxed);
        let last_final_latency_ms = if latency_raw == NO_LATENCY {
            None
        } else {
            Some(latency_raw.max(0))
        };

        let transmit_status_text = EngineTransmission::status_text(
            engine_id.as_deref(),
            Some(selected_engine_id),
            running,
            Some(remote_url),
        );

        TelemetryDto {
            running,
            mode,
            capture_active: active.has(AudioPaths::CAPTURE),
            playback_active: active.has(AudioPaths::PLAYBACK),
            engine_active: active.has(AudioPaths::ENGINE),
            input_peak,
            capture_name,
            render_name,
            engine_id,
            engine_name,
            engine_status,
            sent_bytes,
            dropped_chunks,
            playback_overflows,
            queue_length: queue_len,
            queue_capacity: ENGINE_QUEUE_CAPACITY,
            last_final_latency_ms,
            transmit_status_text,
            recording,
            recording_elapsed_sec,
        }
    }

    /// 진행 중인 엔진 시작 취소 신호를 즉시 발생시킨다 (종료/중지 경합 안전).
    pub fn request_stop_cancel(&self) {
        if let Ok(g) = self.engine_start_cancel.lock() {
            if let Some(c) = g.as_ref() {
                c.cancel();
            }
        }
    }

    pub async fn start(&self, settings: AppSettings) -> Result<Option<String>, String> {
        let _gate = self.session_gate.lock().await;
        let auto_record = settings.auto_record;
        let minutes_folder = settings.minutes_folder_path.clone();
        tracing::info!(
            engine_id = %settings.engine_id,
            mode = ?settings.output_mode,
            source_lang = %settings.source_language_hint,
            target_lang = %settings.target_language,
            auto_record,
            "audio session starting"
        );
        {
            let mut g = self.state.lock().map_err(|_| "잠금 오류".to_string())?;
            if g.running {
                return Err("이미 실행 중입니다.".to_string());
            }
            g.mode = settings.output_mode;
            g.engine_id = Some(settings.engine_id.clone());
            g.configured_capture_id = settings.capture_device_id.clone();
            g.configured_render_id = settings.render_device_id.clone();
            g.settings_snapshot = settings;
            g.engine_blocked = false;
            g.last_capture_recovery = None;
            g.running = true;
        }
        self.sync_live_stats();

        let mut rec_start_notice: Option<String> = None;
        if auto_record {
            let err_tx = self.events_tx.clone();
            let folder_owned = minutes_folder;
            let start_res = tokio::task::spawn_blocking(move || {
                Mp3Recorder::start(
                    folder_owned.as_deref(),
                    Some(Box::new(move |err| {
                        let _ = err_tx.send(SessionEvent::Notice(format!(
                            "녹음 중 오류가 발생했습니다: {err}"
                        )));
                    })),
                )
            })
            .await;

            match start_res {
                Ok(Ok(rec)) => {
                    tracing::info!(file = ?rec.path().file_name(), "mp3 recording started");
                    let sink = rec.sink();
                    if let Ok(mut slot) = self.recorder_sink_slot.lock() {
                        *slot = Some(sink);
                    }
                    let old_rec = self
                        .state
                        .lock()
                        .ok()
                        .and_then(|mut g| g.recorder.replace(rec));
                    if let Some(prev) = old_rec {
                        let _ = tokio::task::spawn_blocking(move || prev.finish()).await;
                    }
                }
                Ok(Err(err)) => {
                    tracing::warn!(error = %err, "mp3 recording failed to start");
                    rec_start_notice = Some(format!("녹음을 시작하지 못했습니다: {err}"));
                }
                Err(join_err) => {
                    rec_start_notice = Some(format!("녹음을 시작하지 못했습니다: {join_err}"));
                }
            }
        }

        self.reconcile(false).await;

        let capture_ok = self
            .state
            .lock()
            .map(|g| g.active.has(AudioPaths::CAPTURE))
            .unwrap_or(false);
        if !capture_ok {
            if let Ok(mut slot) = self.recorder_sink_slot.lock() {
                *slot = None;
            }
            let rec = self.state.lock().ok().and_then(|mut g| g.recorder.take());
            if let Some(recorder) = rec {
                let _ = tokio::task::spawn_blocking(move || recorder.abort()).await;
            }
            if let Ok(mut g) = self.state.lock() {
                g.running = false;
            }
            self.sync_live_stats();
            return Err(AudioNotices::CAPTURE_OPEN_FAILED.to_string());
        }
        Ok(rec_start_notice)
    }

    async fn finish_active_recorder(&self) -> Option<String> {
        if let Ok(mut slot) = self.recorder_sink_slot.lock() {
            *slot = None;
        }
        let rec = self.state.lock().ok().and_then(|mut g| g.recorder.take());
        let recorder = rec?;
        let res = tokio::time::timeout(
            Duration::from_secs(5),
            tokio::task::spawn_blocking(move || recorder.finish()),
        )
        .await;
        match res {
            Ok(Ok(Ok(Some(path)))) => {
                let filename = path
                    .file_name()
                    .and_then(|s| s.to_str())
                    .map(str::to_string)
                    .unwrap_or_else(|| path.display().to_string());
                tracing::info!(file = %filename, "mp3 recording saved");
                Some(format!("녹음 저장 완료: {filename}"))
            }
            Ok(Ok(Ok(None))) => None,
            Ok(Ok(Err(msg))) => {
                tracing::warn!(error = %msg, "mp3 recording finish failed");
                Some(format!("녹음 저장 실패: {msg}"))
            }
            Ok(Err(join_err)) => {
                tracing::warn!(error = %join_err, "mp3 recording finish join failed");
                Some(format!("녹음 저장 실패: {join_err}"))
            }
            Err(_) => {
                tracing::warn!("mp3 recording finish timed out");
                Some("녹음 저장 실패: 파일 마무리가 시간 안에 끝나지 않았습니다.".to_string())
            }
        }
    }

    pub async fn stop(&self) -> Option<String> {
        tracing::info!("audio session stopping");
        self.stop_requested.fetch_add(1, Ordering::SeqCst);
        self.request_stop_cancel();
        let _gate = self.session_gate.lock().await;
        if let Ok(mut g) = self.state.lock() {
            g.running = false;
            g.engine_blocked = false;
        }
        self.sync_live_stats();
        self.reconcile(true).await;

        let rec_notice = self.finish_active_recorder().await;

        self.stop_requested.fetch_sub(1, Ordering::SeqCst);
        rec_notice
    }

    pub async fn set_mode(&self, mode: OutputMode) {
        let _gate = self.session_gate.lock().await;
        {
            let Ok(mut g) = self.state.lock() else { return };
            if mode != g.mode {
                g.engine_blocked = false;
            }
            g.mode = mode;
            g.settings_snapshot.output_mode = mode;
        }
        self.sync_live_stats();
        self.reconcile(false).await;
    }

    pub async fn update_settings_runtime(
        &self,
        settings: AppSettings,
        lang_changed: bool,
        devices_changed: bool,
    ) {
        let _gate = self.session_gate.lock().await;
        let (running, cap_changed, ren_changed, active, desired) = {
            let Ok(mut g) = self.state.lock() else { return };
            let cap_ch = g.configured_capture_id != settings.capture_device_id;
            let ren_ch = g.configured_render_id != settings.render_device_id;
            g.configured_capture_id = settings.capture_device_id.clone();
            g.configured_render_id = settings.render_device_id.clone();
            g.mode = settings.output_mode;
            g.engine_id = Some(settings.engine_id.clone());
            g.settings_snapshot = settings;
            let des = Self::desired_paths_locked(&g);
            (g.running, cap_ch, ren_ch, g.active, des)
        };
        self.sync_live_stats();
        if !running && active.is_empty() && desired.is_empty() {
            return;
        }

        if devices_changed && cap_changed {
            if let Ok(mut g) = self.state.lock() {
                g.engine_blocked = false;
            }
            let plan = OutputModeRules::plan(active, AudioPaths::NONE);
            self.run_plan(&plan).await;
        } else if devices_changed && ren_changed && active.has(AudioPaths::PLAYBACK) {
            self.stop_playback(true).await;
        }

        if running && lang_changed {
            if let Ok(mut g) = self.state.lock() {
                g.engine_blocked = false;
            }
            let eng_active = self
                .state
                .lock()
                .map(|g| g.active.has(AudioPaths::ENGINE))
                .unwrap_or(false);
            if eng_active {
                self.stop_engine().await;
            }
        }

        self.reconcile(false).await;
        if running && cap_changed {
            let cap_ok = self
                .state
                .lock()
                .map(|g| g.active.has(AudioPaths::CAPTURE))
                .unwrap_or(false);
            if !cap_ok {
                if let Ok(mut g) = self.state.lock() {
                    g.running = false;
                }
                self.sync_live_stats();
                if let Some(rec_notice) = self.finish_active_recorder().await {
                    self.notify(&rec_notice);
                }
            }
        }
    }

    pub async fn handle_device_change(&self, change: DeviceChange) {
        let _gate = self.session_gate.lock().await;
        let (action, before_active) = {
            let Ok(g) = self.state.lock() else { return };
            let desired = Self::desired_paths_locked(&g);
            let act = DeviceChangeRules::decide(
                &change,
                g.running,
                g.active,
                desired,
                g.active_capture_id.as_deref(),
                g.active_render_id.as_deref(),
            );
            (act, g.active)
        };

        match action {
            DeviceChangeAction::DropCapture => {
                self.stop_capture().await;
                if self.try_reopen_capture_after_loss().await {
                    self.notify(AudioNotices::DEVICE_RECOVERED);
                } else {
                    self.notify(AudioNotices::CAPTURE_LOST);
                }
            }
            DeviceChangeAction::DropPlayback => {
                self.stop_playback(false).await;
                self.notify(AudioNotices::RENDER_LOST);
            }
            DeviceChangeAction::Reconcile => {
                self.reconcile(true).await;
                let after = self
                    .state
                    .lock()
                    .map(|g| g.active)
                    .unwrap_or(AudioPaths::NONE);
                if !after.diff(before_active).is_empty() {
                    self.notify(AudioNotices::DEVICE_RECOVERED);
                }
            }
            DeviceChangeAction::None => {}
        }
    }

    pub async fn handle_default_device_changed(&self) {
        let _gate = self.session_gate.lock().await;
        let (action, before_active) = {
            let Ok(g) = self.state.lock() else { return };
            let desired = Self::desired_paths_locked(&g);
            (
                DeviceChangeRules::decide_after_default_changed(g.running, g.active, desired),
                g.active,
            )
        };
        if action != DeviceChangeAction::Reconcile {
            return;
        }
        self.reconcile(true).await;
        let after = self
            .state
            .lock()
            .map(|g| g.active)
            .unwrap_or(AudioPaths::NONE);
        if !after.diff(before_active).is_empty() {
            self.notify(AudioNotices::DEVICE_RECOVERED);
        }
    }

    async fn handle_capture_faulted(&self, gen: u64) {
        if self.capture_gen.load(Ordering::Acquire) != gen {
            return;
        }
        let _gate = self.session_gate.lock().await;
        if self.capture_gen.load(Ordering::Acquire) != gen {
            return;
        }
        self.stop_capture().await;
        if self.try_reopen_capture_after_loss().await {
            self.notify(AudioNotices::DEVICE_RECOVERED);
        } else {
            self.notify(AudioNotices::CAPTURE_LOST);
        }
    }

    async fn handle_playback_faulted(&self, gen: u64) {
        if self.playback_gen.load(Ordering::Acquire) != gen {
            return;
        }
        let _gate = self.session_gate.lock().await;
        if self.playback_gen.load(Ordering::Acquire) != gen {
            return;
        }
        self.stop_playback(false).await;
        self.notify(AudioNotices::RENDER_LOST);
    }

    async fn handle_engine_faulted(&self, gen: u64) {
        if self.engine_gen.load(Ordering::Acquire) != gen {
            return;
        }
        let _gate = self.session_gate.lock().await;
        if self.engine_gen.load(Ordering::Acquire) != gen {
            return;
        }
        if let Ok(mut g) = self.state.lock() {
            g.engine_blocked = true;
        }
        self.stop_engine().await;
        let msg = self
            .state
            .lock()
            .ok()
            .and_then(|g| g.last_engine_message.clone());
        let user_msg = EngineNoticeMapper::for_status(EngineStatus::Faulted, msg.as_deref())
            .unwrap_or(AudioNotices::ENGINE_FAULTED);
        self.notify(user_msg);
    }

    async fn try_reopen_capture_after_loss(&self) -> bool {
        let now = Instant::now();
        let should = {
            let Ok(mut g) = self.state.lock() else {
                return false;
            };
            let since = g.last_capture_recovery.map(|prev| now.duration_since(prev));
            let keep_alive = g.running || Self::desired_paths_locked(&g).has(AudioPaths::CAPTURE);
            let ok = DeviceChangeRules::should_reconcile_after_capture_loss(
                keep_alive,
                g.configured_capture_id.as_deref(),
                since,
            );
            if ok {
                g.last_capture_recovery = Some(now);
            }
            ok
        };
        if !should {
            return false;
        }
        self.reconcile(true).await;
        self.state
            .lock()
            .map(|g| g.active.has(AudioPaths::CAPTURE))
            .unwrap_or(false)
    }

    fn desired_paths_locked(g: &SessionState) -> AudioPaths {
        let mut desired = OutputModeRules::desired(g.running, g.mode);
        if g.engine_blocked {
            desired.remove(AudioPaths::ENGINE);
        }
        desired
    }

    async fn reconcile(&self, quiet: bool) {
        if let Ok(mut g) = self.state.lock() {
            g.quiet_reconcile = quiet;
        }
        for _pass in 0..2 {
            let plan = {
                let Ok(mut g) = self.state.lock() else {
                    break;
                };
                g.stale_dependents = false;
                let desired = Self::desired_paths_locked(&g);
                OutputModeRules::plan(g.active, desired)
            };
            self.run_plan(&plan).await;
            let stale = self
                .state
                .lock()
                .map(|g| g.stale_dependents)
                .unwrap_or(false);
            if !stale {
                break;
            }
        }
        if let Ok(mut g) = self.state.lock() {
            g.quiet_reconcile = false;
        }
        self.sync_live_stats();
    }

    async fn run_plan(&self, plan: &[PathAction]) {
        for action in plan {
            match action {
                PathAction::StartCapture => {
                    self.start_capture().await;
                }
                PathAction::StartPlayback => {
                    let cap_active = self
                        .state
                        .lock()
                        .map(|g| g.active.has(AudioPaths::CAPTURE))
                        .unwrap_or(false);
                    if cap_active {
                        self.start_playback().await;
                    }
                }
                PathAction::StopPlayback => {
                    self.stop_playback(true).await;
                }
                PathAction::StopEngine => {
                    self.stop_engine().await;
                }
                PathAction::StartEngine => {
                    let cap_active = self
                        .state
                        .lock()
                        .map(|g| g.active.has(AudioPaths::CAPTURE))
                        .unwrap_or(false);
                    if cap_active {
                        self.start_engine().await;
                    }
                }
                PathAction::StopCapture => {
                    self.stop_capture().await;
                }
            }
        }
    }

    async fn start_capture(&self) {
        let (effective_cap, require_first_frame) = {
            let Ok(g) = self.state.lock() else { return };
            let cap = resolve_effective_capture_id(
                g.configured_capture_id.as_deref(),
                g.capture_override_id.as_deref(),
            )
            .map(str::to_string);
            (cap, g.running)
        };
        let gen = self.capture_gen.fetch_add(1, Ordering::AcqRel) + 1;

        match self
            .worker
            .start_capture(
                effective_cap,
                gen,
                self.capture_gen.clone(),
                self.engine_queue_slot.clone(),
                self.playback_ring_slot.clone(),
                self.recorder_sink_slot.clone(),
                self.stats.input_peak_bits.clone(),
                self.session_clock,
                self.capture_fault_tx.clone(),
                require_first_frame,
            )
            .await
        {
            Ok(info) => {
                tracing::info!(
                    device = %info.device_name,
                    sample_rate = info.format.sample_rate,
                    channels = info.format.channels,
                    bits = info.format.bits_per_sample,
                    is_float = info.format.is_float,
                    "capture started"
                );
                let (stale_pb, stale_eng) = {
                    let Ok(mut g) = self.state.lock() else { return };
                    let pb_stale = g.active.has(AudioPaths::PLAYBACK)
                        && g.playback_format.as_ref() != Some(&info.format);
                    let eng_stale = g.active.has(AudioPaths::ENGINE)
                        && g.pump_format.as_ref() != Some(&info.format);
                    g.capture_format = Some(info.format);
                    g.capture_wave_format = Some(info.wave_format);
                    g.active_capture_id = Some(info.device_id);
                    g.active.insert(AudioPaths::CAPTURE);
                    if let Ok(mut cn) = self.stats.capture_name.lock() {
                        *cn = Some(info.device_name);
                    }
                    (pb_stale, eng_stale)
                };
                if stale_pb {
                    self.stop_playback(false).await;
                    if let Ok(mut g) = self.state.lock() {
                        g.stale_dependents = true;
                    }
                }
                if stale_eng {
                    self.stop_engine().await;
                    if let Ok(mut g) = self.state.lock() {
                        g.stale_dependents = true;
                    }
                }
                self.sync_live_stats();
            }
            Err(err) => {
                tracing::warn!(error = ?err, require_first_frame, "capture start failed");
                self.stop_capture().await;
                let msg = match err {
                    CaptureStartError::SilentTimeout => AudioNotices::CAPTURE_SILENT_TIMEOUT,
                    CaptureStartError::OpenFailed => AudioNotices::CAPTURE_OPEN_FAILED,
                };
                self.notify_failure(msg);
            }
        }
    }

    async fn stop_capture(&self) {
        self.capture_gen.fetch_add(1, Ordering::AcqRel);
        self.worker.stop_capture().await;
        if let Ok(mut g) = self.state.lock() {
            g.capture_format = None;
            g.capture_wave_format = None;
            g.active_capture_id = None;
            g.active.remove(AudioPaths::CAPTURE);
        }
        if let Ok(mut cn) = self.stats.capture_name.lock() {
            *cn = None;
        }
        self.stats.input_peak_bits.store(0, Ordering::Relaxed);
        self.sync_live_stats();
    }

    async fn start_playback(&self) {
        let (effective_ren, cap_fmt, cap_wf) = {
            let Ok(g) = self.state.lock() else { return };
            let Some(fmt) = g.capture_format.clone() else { return };
            let Some(wf) = g.capture_wave_format.clone() else { return };
            let ren = resolve_effective_render_id(
                g.configured_render_id.as_deref(),
                g.render_override_id.as_deref(),
            )
            .map(str::to_string);
            (ren, fmt, wf)
        };
        let gen = self.playback_gen.fetch_add(1, Ordering::AcqRel) + 1;

        match self
            .worker
            .start_playback(
                effective_ren,
                cap_fmt.clone(),
                cap_wf,
                gen,
                self.playback_gen.clone(),
                self.playback_ring_slot.clone(),
                self.stats.playback_overflows.clone(),
                self.playback_fault_tx.clone(),
            )
            .await
        {
            Ok(info) => {
                tracing::info!(device = %info.device_name, "playback started");
                if let Ok(mut g) = self.state.lock() {
                    g.playback_format = Some(cap_fmt);
                    g.active_render_id = Some(info.device_id);
                    g.active.insert(AudioPaths::PLAYBACK);
                }
                if let Ok(mut rn) = self.stats.render_name.lock() {
                    *rn = Some(info.device_name);
                }
                self.sync_live_stats();
            }
            Err(()) => {
                tracing::warn!("playback start failed");
                self.stop_playback(false).await;
                self.notify_failure(AudioNotices::RENDER_OPEN_FAILED);
            }
        }
    }

    async fn stop_playback(&self, fade: bool) {
        self.playback_gen.fetch_add(1, Ordering::AcqRel);
        self.worker.stop_playback(fade).await;
        if let Ok(mut ring) = self.playback_ring_slot.lock() {
            *ring = None;
        }
        if let Ok(mut g) = self.state.lock() {
            g.playback_format = None;
            g.active_render_id = None;
            g.active.remove(AudioPaths::PLAYBACK);
        }
        if let Ok(mut rn) = self.stats.render_name.lock() {
            *rn = None;
        }
        self.sync_live_stats();
    }

    async fn start_engine(&self) {
        if self.stop_requested.load(Ordering::Acquire) != 0 {
            return;
        }

        let gen = self.engine_gen.fetch_add(1, Ordering::AcqRel) + 1;
        let start_cancel = CancelToken::new();
        if let Ok(mut c) = self.engine_start_cancel.lock() {
            *c = Some(start_cancel.clone());
        }

        let (engine_id, settings_snap, cap_fmt) = {
            let Ok(g) = self.state.lock() else {
                self.clear_start_cancel();
                return;
            };
            let Some(eid) = g.engine_id.clone() else {
                self.clear_start_cancel();
                return;
            };
            let Some(fmt) = g.capture_format.clone() else {
                self.clear_start_cancel();
                return;
            };
            (eid, g.settings_snapshot.clone(), fmt)
        };

        let provider = self.create_provider(&engine_id, &settings_snap);
        let (ev_tx, mut ev_rx) = mpsc::unbounded_channel::<EngineEvent>();

        if let Ok(mut g) = self.state.lock() {
            g.provider = Some(provider.clone());
            g.last_engine_message = None;
            g.reconnecting = false;
        }
        if let Ok(mut en) = self.stats.engine_name.lock() {
            *en = Some(provider.name().to_string());
        }
        if let Ok(mut eid_stat) = self.stats.engine_id.lock() {
            *eid_stat = Some(engine_id.clone());
        }
        self.stats
            .last_final_latency_ms
            .store(NO_LATENCY, Ordering::Relaxed);
        self.stats.engine_busy.store(true, Ordering::Release);

        // 공급자 이벤트 브리지 태스크
        let stats_ev = self.stats.clone();
        let state_ev = self.state.clone();
        let eng_gen_ev = self.engine_gen.clone();
        let fault_tx_ev = self.engine_fault_tx.clone();
        let out_tx_ev = self.events_tx.clone();
        let session_clock = self.session_clock;
        let ev_task = tokio::spawn(async move {
            while let Some(ev) = ev_rx.recv().await {
                if eng_gen_ev.load(Ordering::Acquire) != gen {
                    break;
                }
                match ev {
                    EngineEvent::Caption(update) => {
                        if let Some(lat_ms) = update.final_latency_ms(session_clock.elapsed()) {
                            stats_ev
                                .last_final_latency_ms
                                .store(lat_ms, Ordering::Relaxed);
                        }
                        let _ = out_tx_ev.send(SessionEvent::Caption(update));
                    }
                    EngineEvent::Status { status, message } => {
                        if let Ok(mut st) = stats_ev.engine_status.lock() {
                            *st = status;
                        }
                        let notice_text = {
                            let Ok(mut g) = state_ev.lock() else {
                                continue;
                            };
                            g.last_engine_message = message.clone();
                            if status == EngineStatus::Faulted {
                                let _ = fault_tx_ev.send(gen);
                                None
                            } else if status == EngineStatus::Reconnecting {
                                g.reconnecting = true;
                                EngineNoticeMapper::for_status(status, message.as_deref())
                                    .map(str::to_string)
                            } else if status == EngineStatus::Running {
                                let mapped =
                                    EngineNoticeMapper::for_status(status, message.as_deref())
                                        .map(str::to_string);
                                if g.reconnecting {
                                    g.reconnecting = false;
                                    mapped.or_else(|| {
                                        Some(EngineNoticeMapper::RECONNECTED.to_string())
                                    })
                                } else {
                                    mapped
                                }
                            } else {
                                None
                            }
                        };
                        if let Some(txt) = notice_text {
                            let _ = out_tx_ev.send(SessionEvent::Notice(txt));
                        }
                    }
                    EngineEvent::Warning(message) => {
                        let _ = out_tx_ev.send(SessionEvent::Notice(message));
                    }
                }
            }
        });

        if let Ok(mut g) = self.state.lock() {
            g.provider_events_task = Some(ev_task);
        }

        if self.stop_requested.load(Ordering::Acquire) != 0 || start_cancel.is_cancelled() {
            self.abort_engine_start(provider).await;
            self.clear_start_cancel();
            return;
        }

        let start_res = tokio::select! {
            _ = start_cancel.cancelled() => Err("cancelled".to_string()),
            _ = tokio::time::sleep(ENGINE_START_TIMEOUT) => Err("timeout".to_string()),
            res = provider.start(ev_tx, start_cancel.clone()) => res,
        };

        self.clear_start_cancel();

        match start_res {
            Ok(()) => {
                if self.stop_requested.load(Ordering::Acquire) != 0 {
                    self.abort_engine_start(provider).await;
                    return;
                }
                let queue = BoundedAudioQueue::new(ENGINE_QUEUE_CAPACITY);
                let fault_tx = self.engine_fault_tx.clone();
                let pump = EnginePump::start(queue.clone(), provider, cap_fmt, move || {
                    let _ = fault_tx.send(gen);
                });
                if let Ok(mut g) = self.state.lock() {
                    g.pump = Some(pump);
                    g.active_queue = Some(queue.clone());
                    g.pump_format = g.capture_format.clone();
                    g.active.insert(AudioPaths::ENGINE);
                }
                if let Ok(mut slot) = self.engine_queue_slot.lock() {
                    *slot = Some(queue);
                }
                self.sync_live_stats();
            }
            Err(reason) => {
                let was_cancel_or_timeout = reason == "cancelled" || reason == "timeout";
                self.abort_engine_start(provider).await;
                if let Ok(mut g) = self.state.lock() {
                    g.engine_blocked = true;
                }
                if was_cancel_or_timeout {
                    if self.stop_requested.load(Ordering::Acquire) == 0 {
                        self.notify(AudioNotices::ENGINE_START_CANCELLED);
                    }
                } else {
                    let msg = self
                        .state
                        .lock()
                        .ok()
                        .and_then(|g| g.last_engine_message.clone());
                    let mapped =
                        EngineNoticeMapper::for_status(EngineStatus::Faulted, msg.as_deref())
                            .unwrap_or(AudioNotices::ENGINE_FAULTED);
                    self.notify(mapped);
                }
            }
        }
    }

    async fn abort_engine_start(&self, provider: Arc<dyn SpeechProvider>) {
        self.engine_gen.fetch_add(1, Ordering::AcqRel);
        if let Ok(mut slot) = self.engine_queue_slot.lock() {
            *slot = None;
        }
        let (pump, queue, ev_task) = {
            let Ok(mut g) = self.state.lock() else { return };
            g.provider = None;
            g.pump_format = None;
            g.active.remove(AudioPaths::ENGINE);
            (
                g.pump.take(),
                g.active_queue.take(),
                g.provider_events_task.take(),
            )
        };
        if let Some(p) = pump {
            let _ = p.dispose().await;
        }
        let _ = queue;
        let _ = tokio::time::timeout(Duration::from_secs(5), provider.stop()).await;
        if let Some(t) = ev_task {
            t.abort();
        }
        if let Ok(mut en) = self.stats.engine_name.lock() {
            *en = None;
        }
        if let Ok(mut st) = self.stats.engine_status.lock() {
            *st = EngineStatus::Stopped;
        }
        self.stats.engine_busy.store(false, Ordering::Release);
        self.sync_live_stats();
    }

    async fn stop_engine(&self) {
        if let Ok(mut slot) = self.engine_queue_slot.lock() {
            *slot = None;
        }

        let (pump, queue, provider) = {
            let Ok(mut g) = self.state.lock() else { return };
            (g.pump.take(), g.active_queue.take(), g.provider.clone())
        };

        if let Some(p) = pump {
            let sent = p.dispose().await;
            self.stats.sent_total.fetch_add(sent, Ordering::Relaxed);
        }
        if let Some(q) = queue {
            self.stats
                .dropped_total
                .fetch_add(q.dropped_count(), Ordering::Relaxed);
        }

        if let Some(prov) = provider {
            let _ = tokio::time::timeout(ENGINE_STOP_TIMEOUT, prov.stop()).await;
        }

        // 드레인 자막을 이벤트 채널로 먼저 보낸 뒤 세대를 올려 정리한다.
        tokio::task::yield_now().await;
        self.engine_gen.fetch_add(1, Ordering::AcqRel);

        let ev_task = {
            let Ok(mut g) = self.state.lock() else { return };
            g.provider = None;
            g.pump_format = None;
            g.active.remove(AudioPaths::ENGINE);
            g.provider_events_task.take()
        };
        if let Some(t) = ev_task {
            let _ = tokio::time::timeout(Duration::from_millis(200), t).await;
        }

        if let Ok(mut en) = self.stats.engine_name.lock() {
            *en = None;
        }
        if let Ok(mut st) = self.stats.engine_status.lock() {
            *st = EngineStatus::Stopped;
        }
        self.stats.engine_busy.store(false, Ordering::Release);
        self.sync_live_stats();

        let _ = self.events_tx.send(SessionEvent::EngineStopped);
    }

    fn clear_start_cancel(&self) {
        if let Ok(mut c) = self.engine_start_cancel.lock() {
            *c = None;
        }
    }

    pub async fn update_glossary_runtime(&self, settings: &AppSettings) {
        let provider = self
            .state
            .lock()
            .ok()
            .and_then(|mut g| {
                g.settings_snapshot.glossary_entries = settings.glossary_entries.clone();
                g.settings_snapshot.glossary_hints = settings.glossary_hints.clone();
                if g.running {
                    g.provider.clone()
                } else {
                    None
                }
            });
        if let Some(prov) = provider {
            let terms = build_effective_hint_terms(
                &settings.glossary_entries,
                &settings.glossary_hints,
            );
            prov.update_glossary(settings.glossary_entries.clone(), terms)
                .await;
        }
    }

    fn create_provider(&self, engine_id: &str, settings: &AppSettings) -> Arc<dyn SpeechProvider> {
        let effective_terms =
            build_effective_hint_terms(&settings.glossary_entries, &settings.glossary_hints);
        match engine_id {
            EngineIds::COHERE => {
                let endpoint = try_normalize_websocket_url(Some(&settings.remote_server_url))
                    .unwrap_or_else(|_| "invalid://invalid".to_string());
                let mut opts = CohereRemoteOptions::new(
                    endpoint,
                    &settings.source_language_hint,
                    &settings.target_language,
                );
                opts.glossary_replacements = settings.glossary_entries.clone();
                opts.glossary_terms = effective_terms;
                Arc::new(CohereRemoteSpeechProvider::new(opts, self.secrets.clone()))
            }
            EngineIds::SONIOX => {
                let model = if settings.soniox_model.trim().is_empty() {
                    "stt-rt-v6".to_string()
                } else {
                    settings.soniox_model.trim().to_string()
                };
                let target = if settings.target_language.trim().is_empty() {
                    "ko".to_string()
                } else {
                    settings.target_language.trim().to_string()
                };
                let hints = build_language_hints(Some(&settings.source_language_hint), &target);
                let mut opts = SonioxOptions::default();
                opts.model = model;
                opts.language_hints = hints;
                opts.target_language = target;
                opts.context_terms = effective_terms;
                Arc::new(SonioxSpeechProvider::new(opts, self.secrets.clone()))
            }
            _ => Arc::new(FakeSpeechProvider::create_demo()),
        }
    }

    fn sync_live_stats(&self) {
        if let Ok(g) = self.state.lock() {
            self.stats.running.store(g.running, Ordering::Release);
            if let Ok(mut m) = self.stats.mode.lock() {
                *m = g.mode;
            }
            if let Ok(mut a) = self.stats.active_paths.lock() {
                *a = g.active;
            }
        }
    }

    fn notify(&self, msg: &str) {
        let _ = self.events_tx.send(SessionEvent::Notice(msg.to_string()));
    }

    fn notify_failure(&self, msg: &str) {
        let quiet = self
            .state
            .lock()
            .map(|g| g.quiet_reconcile)
            .unwrap_or(false);
        if !quiet {
            self.notify(msg);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn vb_cable_override_routing_prevents_howling_when_settings_are_none() {
        // 설정이 None("(시스템 기본)")이어도 캡처는 CABLE Output, 재생은 원래 스피커로 분리 라우팅되어야 한다.
        let eff_cap = resolve_effective_capture_id(None, Some("cable-output-id"));
        let eff_ren = resolve_effective_render_id(None, Some("original-speaker-id"));
        assert_eq!(eff_cap, Some("cable-output-id"));
        assert_eq!(eff_ren, Some("original-speaker-id"));
        assert_ne!(eff_cap, eff_ren);

        // 사용자가 명시적으로 장치를 지정한 경우 사용자 설정이 우선한다.
        assert_eq!(
            resolve_effective_capture_id(Some("user-mic"), Some("cable-output-id")),
            Some("user-mic")
        );
        assert_eq!(
            resolve_effective_render_id(Some("user-headset"), Some("original-speaker-id")),
            Some("user-headset")
        );
    }

    #[tokio::test]
    async fn session_gate_serializes_concurrent_operations() {
        let gate = Arc::new(AsyncMutex::new(()));
        let log = Arc::new(Mutex::new(Vec::<&'static str>::new()));

        let g1 = gate.clone();
        let l1 = log.clone();
        let t1 = tokio::spawn(async move {
            let _guard = g1.lock().await;
            l1.lock().unwrap().push("start-enter");
            tokio::time::sleep(Duration::from_millis(40)).await;
            l1.lock().unwrap().push("start-exit");
        });

        tokio::time::sleep(Duration::from_millis(5)).await;
        let g2 = gate.clone();
        let l2 = log.clone();
        let t2 = tokio::spawn(async move {
            let _guard = g2.lock().await;
            l2.lock().unwrap().push("stop-enter");
            l2.lock().unwrap().push("stop-exit");
        });

        t1.await.unwrap();
        t2.await.unwrap();

        assert_eq!(
            *log.lock().unwrap(),
            vec!["start-enter", "start-exit", "stop-enter", "stop-exit"]
        );
    }
}
