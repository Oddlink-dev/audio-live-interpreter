use std::collections::VecDeque;
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering};
use std::sync::{mpsc as std_mpsc, Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

use tokio::sync::{mpsc, oneshot};
use wasapi::{
    Device, DeviceCollection, Direction, Role, SampleType, StreamMode, WaveFormat,
};
use windows::core::{implement, PCWSTR};
use windows::Win32::Foundation::PROPERTYKEY;
use windows::Win32::Media::Audio::{
    eMultimedia, EDataFlow, ERole, IMMDeviceEnumerator, IMMNotificationClient,
    IMMNotificationClient_Impl, MMDeviceEnumerator, DEVICE_STATE, DEVICE_STATE_ACTIVE,
};
use windows::Win32::System::Com::{CoCreateInstance, CoInitializeEx, CoUninitialize, CLSCTX_ALL, COINIT_MULTITHREADED};

use crate::audio::devices::{DeviceChange, DeviceEvent};
use crate::audio::policy_config::{find_cables, DefaultOutputSwitch};
use crate::audio::recorder::RecorderSink;
use crate::audio::{chunk_start, peak, AudioChunk, AudioFormat, BoundedAudioQueue};
use crate::ipc::{AudioDeviceDto, AudioDevicesDto, CablePromptDto};

const PLAYBACK_RING_DURATION_MS: u64 = 500;
const FADE_DURATION_MS: u64 = 150;
const CAPTURE_BUFFER_HNS: i64 = 2_000_000; // 200ms
const PLAYBACK_BUFFER_HNS: i64 = 1_000_000; // 100ms

/// WASAPI 공유 모드 재생 스트림 설정 상수/생성기 (단위 테스트 검증 대상).
pub fn build_playback_stream_mode() -> StreamMode {
    StreamMode::EventsShared {
        autoconvert: true,
        buffer_duration_hns: PLAYBACK_BUFFER_HNS,
    }
}

/// WASAPI 공유 모드 캡처 스트림 설정 생성기.
pub fn build_capture_stream_mode() -> StreamMode {
    StreamMode::EventsShared {
        autoconvert: false,
        buffer_duration_hns: CAPTURE_BUFFER_HNS,
    }
}

/// 500ms 재생 링버퍼 + 150ms 페이드 인/아웃 램프.
pub struct PlaybackRing {
    buffer: VecDeque<u8>,
    capacity_bytes: usize,
    overflows: Arc<AtomicU64>,
}

impl PlaybackRing {
    pub fn new(format: &AudioFormat, overflows: Arc<AtomicU64>) -> Self {
        let cap_bytes = ((format.avg_bytes_per_sec() * PLAYBACK_RING_DURATION_MS) / 1000) as usize;
        let aligned_cap = cap_bytes.max(format.block_align() * 64);
        Self {
            buffer: VecDeque::with_capacity(aligned_cap),
            capacity_bytes: aligned_cap,
            overflows,
        }
    }

    pub fn push_bytes(&mut self, data: &[u8]) {
        if data.is_empty() {
            return;
        }
        if self.buffer.len() + data.len() > self.capacity_bytes {
            self.overflows.fetch_add(1, Ordering::Relaxed);
            let need_drop = (self.buffer.len() + data.len()).saturating_sub(self.capacity_bytes);
            let drop_len = need_drop.min(self.buffer.len());
            self.buffer.drain(..drop_len);
        }
        let copy_slice = if data.len() > self.capacity_bytes {
            &data[data.len() - self.capacity_bytes..]
        } else {
            data
        };
        self.buffer.extend(copy_slice);
    }

    pub fn pop_into_read_fully(&mut self, out: &mut [u8]) {
        let available = self.buffer.len().min(out.len());
        for dst in out.iter_mut().take(available) {
            *dst = self.buffer.pop_front().unwrap_or(0);
        }
        if available < out.len() {
            out[available..].fill(0);
        }
    }
}

/// 150ms 페이드 인/아웃 램프 프로세서.
pub struct FadeRamp {
    gain: f32,
    step_per_frame: f32,
    fading_out: bool,
}

impl FadeRamp {
    pub fn new(sample_rate: u32) -> Self {
        let fade_frames = ((sample_rate as f32) * (FADE_DURATION_MS as f32 / 1000.0)).max(1.0);
        Self {
            gain: 0.0,
            step_per_frame: 1.0 / fade_frames,
            fading_out: false,
        }
    }

    pub fn trigger_fade_out(&mut self) {
        self.fading_out = true;
    }

    pub fn apply_in_place(&mut self, buf: &mut [u8], format: &AudioFormat) {
        let channels = format.channels as usize;
        let bps = (format.bits_per_sample / 8) as usize;
        let frame_bytes = channels * bps;
        if frame_bytes == 0 {
            return;
        }
        let frames = buf.len() / frame_bytes;
        for f in 0..frames {
            if self.fading_out {
                self.gain = (self.gain - self.step_per_frame).max(0.0);
            } else if self.gain < 1.0 {
                self.gain = (self.gain + self.step_per_frame).min(1.0);
            }
            if (self.gain - 1.0).abs() < 1e-6 && !self.fading_out {
                continue;
            }
            let base = f * frame_bytes;
            for c in 0..channels {
                let idx = base + c * bps;
                if format.is_float {
                    let s = f32::from_le_bytes([buf[idx], buf[idx + 1], buf[idx + 2], buf[idx + 3]]);
                    let scaled = s * self.gain;
                    buf[idx..idx + 4].copy_from_slice(&scaled.to_le_bytes());
                } else {
                    let s = i16::from_le_bytes([buf[idx], buf[idx + 1]]);
                    let scaled = ((s as f32) * self.gain).round().clamp(-32768.0, 32767.0) as i16;
                    buf[idx..idx + 2].copy_from_slice(&scaled.to_le_bytes());
                }
            }
        }
    }
}

#[derive(Debug, Clone)]
pub struct CaptureStartedInfo {
    pub format: AudioFormat,
    pub wave_format: WaveFormat,
    pub device_id: String,
    pub device_name: String,
}

#[derive(Debug, Clone)]
pub struct PlaybackStartedInfo {
    pub device_id: String,
    pub device_name: String,
}

pub enum ComCommand {
    ListDevices {
        reply: oneshot::Sender<AudioDevicesDto>,
    },
    CheckCablePrompt {
        reply: oneshot::Sender<CablePromptDto>,
    },
    SwitchToCable {
        reply: oneshot::Sender<Result<(Option<String>, Option<String>), String>>,
    },
    RestorePending {
        reply: oneshot::Sender<Result<bool, String>>,
    },
    StartCapture {
        device_id: Option<String>,
        gen: u64,
        capture_gen: Arc<AtomicU64>,
        engine_queue: Arc<Mutex<Option<Arc<BoundedAudioQueue>>>>,
        playback_ring: Arc<Mutex<Option<PlaybackRing>>>,
        recorder_sink: Arc<Mutex<Option<RecorderSink>>>,
        peak_bits: Arc<AtomicU32>,
        session_clock: Instant,
        fault_tx: mpsc::UnboundedSender<u64>,
        require_first_frame: bool,
        reply: oneshot::Sender<Result<CaptureStartedInfo, CaptureStartError>>,
    },
    StopCapture {
        reply: oneshot::Sender<()>,
    },
    StartPlayback {
        device_id: Option<String>,
        format: AudioFormat,
        wave_format: WaveFormat,
        gen: u64,
        playback_gen: Arc<AtomicU64>,
        playback_ring: Arc<Mutex<Option<PlaybackRing>>>,
        overflows: Arc<AtomicU64>,
        fault_tx: mpsc::UnboundedSender<u64>,
        reply: oneshot::Sender<Result<PlaybackStartedInfo, ()>>,
    },
    StopPlayback {
        fade: bool,
        reply: oneshot::Sender<()>,
    },
    Shutdown {
        reply: oneshot::Sender<()>,
    },
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CaptureStartError {
    OpenFailed,
    SilentTimeout,
}

/// 전용 COM MTA 워커 스레드 핸들.
/// Tauri 메인 스레드(STA)와의 아파트 충돌을 원천 차단하기 위해 모든 WASAPI / IMMDeviceEnumerator /
/// IMMNotificationClient / IPolicyConfig 호출을 단일 `ali-com-audio` MTA 스레드에서 실행한다.
pub struct ComAudioWorker {
    tx: std_mpsc::Sender<ComCommand>,
    thread: Option<JoinHandle<()>>,
}

impl ComAudioWorker {
    pub fn spawn(device_events_tx: mpsc::UnboundedSender<DeviceEvent>) -> Result<Self, String> {
        let (tx, rx) = std_mpsc::channel::<ComCommand>();
        let (ready_tx, ready_rx) = std_mpsc::sync_channel::<Result<(), String>>(1);

        let thread = thread::Builder::new()
            .name("ali-com-audio".to_string())
            .spawn(move || {
                unsafe {
                    let hr = CoInitializeEx(None, COINIT_MULTITHREADED);
                    if hr.is_err() {
                        let _ = ready_tx.send(Err(format!("COM MTA 초기화 실패: {hr:?}")));
                        return;
                    }
                }
                struct ComGuard;
                impl Drop for ComGuard {
                    fn drop(&mut self) {
                        unsafe {
                            CoUninitialize();
                        }
                    }
                }
                let _com_guard = ComGuard;

                let mut state = ComWorkerState::init(device_events_tx);
                let _ = ready_tx.send(Ok(()));

                while let Ok(cmd) = rx.recv() {
                    match cmd {
                        ComCommand::ListDevices { reply } => {
                            let _ = reply.send(state.list_devices());
                        }
                        ComCommand::CheckCablePrompt { reply } => {
                            let _ = reply.send(state.check_cable_prompt());
                        }
                        ComCommand::SwitchToCable { reply } => {
                            let _ = reply.send(state.switch_to_cable());
                        }
                        ComCommand::RestorePending { reply } => {
                            let _ = reply.send(state.output_switch.restore_pending());
                        }
                        ComCommand::StartCapture {
                            device_id,
                            gen,
                            capture_gen,
                            engine_queue,
                            playback_ring,
                            recorder_sink,
                            peak_bits,
                            session_clock,
                            fault_tx,
                            require_first_frame,
                            reply,
                        } => {
                            let res = state.start_capture(
                                device_id.as_deref(),
                                gen,
                                capture_gen,
                                engine_queue,
                                playback_ring,
                                recorder_sink,
                                peak_bits,
                                session_clock,
                                fault_tx,
                                require_first_frame,
                            );
                            let _ = reply.send(res);
                        }
                        ComCommand::StopCapture { reply } => {
                            state.stop_capture();
                            let _ = reply.send(());
                        }
                        ComCommand::StartPlayback {
                            device_id,
                            format,
                            wave_format,
                            gen,
                            playback_gen,
                            playback_ring,
                            overflows,
                            fault_tx,
                            reply,
                        } => {
                            let res = state.start_playback(
                                device_id.as_deref(),
                                format,
                                wave_format,
                                gen,
                                playback_gen,
                                playback_ring,
                                overflows,
                                fault_tx,
                            );
                            let _ = reply.send(res);
                        }
                        ComCommand::StopPlayback { fade, reply } => {
                            state.stop_playback(fade);
                            let _ = reply.send(());
                        }
                        ComCommand::Shutdown { reply } => {
                            state.stop_playback(false);
                            state.stop_capture();
                            state.unregister_notifications();
                            let _ = reply.send(());
                            break;
                        }
                    }
                }
            })
            .map_err(|e| format!("COM 오디오 워커 스레드 생성 실패: {e}"))?;

        ready_rx
            .recv()
            .map_err(|_| "COM 오디오 워커 초기화 응답 없음".to_string())??;

        Ok(Self {
            tx,
            thread: Some(thread),
        })
    }

    pub async fn list_devices(&self) -> AudioDevicesDto {
        let (tx, rx) = oneshot::channel();
        if self.tx.send(ComCommand::ListDevices { reply: tx }).is_err() {
            return AudioDevicesDto::default();
        }
        rx.await.unwrap_or_default()
    }

    pub async fn check_cable_prompt(&self) -> CablePromptDto {
        let (tx, rx) = oneshot::channel();
        if self
            .tx
            .send(ComCommand::CheckCablePrompt { reply: tx })
            .is_err()
        {
            return CablePromptDto {
                kind: "none".to_string(),
                cable_name: None,
            };
        }
        rx.await.unwrap_or(CablePromptDto {
            kind: "none".to_string(),
            cable_name: None,
        })
    }

    pub async fn switch_to_cable(&self) -> Result<(Option<String>, Option<String>), String> {
        let (tx, rx) = oneshot::channel();
        self.tx
            .send(ComCommand::SwitchToCable { reply: tx })
            .map_err(|_| "오디오 워커가 종료되었습니다.".to_string())?;
        rx.await
            .map_err(|_| "오디오 워커 응답이 없습니다.".to_string())?
    }

    pub async fn restore_pending(&self) -> Result<bool, String> {
        let (tx, rx) = oneshot::channel();
        self.tx
            .send(ComCommand::RestorePending { reply: tx })
            .map_err(|_| "오디오 워커가 종료되었습니다.".to_string())?;
        rx.await
            .map_err(|_| "오디오 워커 응답이 없습니다.".to_string())?
    }

    #[allow(clippy::too_many_arguments)]
    pub async fn start_capture(
        &self,
        device_id: Option<String>,
        gen: u64,
        capture_gen: Arc<AtomicU64>,
        engine_queue: Arc<Mutex<Option<Arc<BoundedAudioQueue>>>>,
        playback_ring: Arc<Mutex<Option<PlaybackRing>>>,
        recorder_sink: Arc<Mutex<Option<RecorderSink>>>,
        peak_bits: Arc<AtomicU32>,
        session_clock: Instant,
        fault_tx: mpsc::UnboundedSender<u64>,
        require_first_frame: bool,
    ) -> Result<CaptureStartedInfo, CaptureStartError> {
        let (tx, rx) = oneshot::channel();
        if self
            .tx
            .send(ComCommand::StartCapture {
                device_id,
                gen,
                capture_gen,
                engine_queue,
                playback_ring,
                recorder_sink,
                peak_bits,
                session_clock,
                fault_tx,
                require_first_frame,
                reply: tx,
            })
            .is_err()
        {
            return Err(CaptureStartError::OpenFailed);
        }
        rx.await.unwrap_or(Err(CaptureStartError::OpenFailed))
    }

    pub async fn stop_capture(&self) {
        let (tx, rx) = oneshot::channel();
        if self.tx.send(ComCommand::StopCapture { reply: tx }).is_ok() {
            let _ = rx.await;
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub async fn start_playback(
        &self,
        device_id: Option<String>,
        format: AudioFormat,
        wave_format: WaveFormat,
        gen: u64,
        playback_gen: Arc<AtomicU64>,
        playback_ring: Arc<Mutex<Option<PlaybackRing>>>,
        overflows: Arc<AtomicU64>,
        fault_tx: mpsc::UnboundedSender<u64>,
    ) -> Result<PlaybackStartedInfo, ()> {
        let (tx, rx) = oneshot::channel();
        if self
            .tx
            .send(ComCommand::StartPlayback {
                device_id,
                format,
                wave_format,
                gen,
                playback_gen,
                playback_ring,
                overflows,
                fault_tx,
                reply: tx,
            })
            .is_err()
        {
            return Err(());
        }
        rx.await.unwrap_or(Err(()))
    }

    pub async fn stop_playback(&self, fade: bool) {
        let (tx, rx) = oneshot::channel();
        if self
            .tx
            .send(ComCommand::StopPlayback { fade, reply: tx })
            .is_ok()
        {
            let _ = rx.await;
        }
    }

    pub async fn shutdown(&self) {
        let (tx, rx) = oneshot::channel();
        if self.tx.send(ComCommand::Shutdown { reply: tx }).is_ok() {
            let _ = rx.await;
        }
    }
}

impl Drop for ComAudioWorker {
    fn drop(&mut self) {
        let (tx, _rx) = oneshot::channel();
        let _ = self.tx.send(ComCommand::Shutdown { reply: tx });
        if let Some(handle) = self.thread.take() {
            let _ = handle.join();
        }
    }
}

#[implement(IMMNotificationClient)]
struct NotificationClient {
    tx: mpsc::UnboundedSender<DeviceEvent>,
}

impl IMMNotificationClient_Impl for NotificationClient_Impl {
    fn OnDeviceStateChanged(
        &self,
        pwstrdeviceid: &PCWSTR,
        dwnewstate: DEVICE_STATE,
    ) -> windows_core::Result<()> {
        if !pwstrdeviceid.is_null() {
            if let Ok(id) = unsafe { pwstrdeviceid.to_string() } {
                let _ = self.tx.send(DeviceEvent::DeviceChanged(DeviceChange {
                    device_id: id,
                    is_active: dwnewstate == DEVICE_STATE_ACTIVE,
                }));
            }
        }
        Ok(())
    }

    fn OnDeviceAdded(&self, _pwstrdeviceid: &PCWSTR) -> windows_core::Result<()> {
        Ok(())
    }

    fn OnDeviceRemoved(&self, pwstrdeviceid: &PCWSTR) -> windows_core::Result<()> {
        if !pwstrdeviceid.is_null() {
            if let Ok(id) = unsafe { pwstrdeviceid.to_string() } {
                let _ = self.tx.send(DeviceEvent::DeviceChanged(DeviceChange {
                    device_id: id,
                    is_active: false,
                }));
            }
        }
        Ok(())
    }

    fn OnDefaultDeviceChanged(
        &self,
        _flow: EDataFlow,
        role: ERole,
        pwstrdefaultdeviceid: &PCWSTR,
    ) -> windows_core::Result<()> {
        if role == eMultimedia && !pwstrdefaultdeviceid.is_null() {
            let _ = self.tx.send(DeviceEvent::DefaultMultimediaChanged);
        }
        Ok(())
    }

    fn OnPropertyValueChanged(
        &self,
        _pwstrdeviceid: &PCWSTR,
        _key: &PROPERTYKEY,
    ) -> windows_core::Result<()> {
        Ok(())
    }
}

struct RunningCaptureHandle {
    stop_flag: Arc<AtomicBool>,
    join: Option<JoinHandle<()>>,
}

struct RunningPlaybackHandle {
    stop_flag: Arc<AtomicBool>,
    fade_out_flag: Arc<AtomicBool>,
    join: Option<JoinHandle<()>>,
}

struct ComWorkerState {
    enumerator: Option<IMMDeviceEnumerator>,
    notification_client: Option<IMMNotificationClient>,
    output_switch: DefaultOutputSwitch,
    capture: Option<RunningCaptureHandle>,
    playback: Option<RunningPlaybackHandle>,
}

impl ComWorkerState {
    fn init(events_tx: mpsc::UnboundedSender<DeviceEvent>) -> Self {
        let enumerator: Option<IMMDeviceEnumerator> =
            unsafe { CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL).ok() };
        let notification_client: Option<IMMNotificationClient> = if let Some(en) = &enumerator {
            let client: IMMNotificationClient = NotificationClient { tx: events_tx }.into();
            if unsafe { en.RegisterEndpointNotificationCallback(&client).is_ok() } {
                Some(client)
            } else {
                None
            }
        } else {
            None
        };

        Self {
            enumerator,
            notification_client,
            output_switch: DefaultOutputSwitch::new_windows(),
            capture: None,
            playback: None,
        }
    }

    fn unregister_notifications(&mut self) {
        if let (Some(en), Some(client)) = (&self.enumerator, &self.notification_client) {
            unsafe {
                let _ = en.UnregisterEndpointNotificationCallback(client);
            }
        }
        self.notification_client = None;
        self.enumerator = None;
    }

    fn list_devices(&self) -> AudioDevicesDto {
        AudioDevicesDto {
            capture: list_direction_devices(&Direction::Capture),
            render: list_direction_devices(&Direction::Render),
        }
    }

    fn check_cable_prompt(&self) -> CablePromptDto {
        let devices = self.list_devices();
        let cables = find_cables(&devices.render, &devices.capture);
        if cables.is_empty() {
            return CablePromptDto {
                kind: "offer_install".to_string(),
                cable_name: None,
            };
        }
        if cables
            .iter()
            .any(|(r, _)| !self.output_switch.needs_switch(&r.id))
        {
            return CablePromptDto {
                kind: "none".to_string(),
                cable_name: None,
            };
        }
        CablePromptDto {
            kind: "offer_switch".to_string(),
            cable_name: Some(cables[0].0.name.clone()),
        }
    }

    fn switch_to_cable(&self) -> Result<(Option<String>, Option<String>), String> {
        let devices = self.list_devices();
        let cables = find_cables(&devices.render, &devices.capture);
        let Some((render_cable, capture_cable)) = cables.into_iter().next() else {
            return Err("가상 오디오 장치(VB-CABLE)를 찾을 수 없습니다.".to_string());
        };
        let orig_render = self.output_switch.switch(&render_cable.id)?;
        let cap_override = capture_cable.map(|c| c.id);
        Ok((cap_override, orig_render))
    }

    fn try_get_device_on_current_mta(
        enumerator: &IMMDeviceEnumerator,
        id: Option<&str>,
        dir: Direction,
    ) -> Option<Device> {
        if let Some(id_str) = id {
            let wide: Vec<u16> = id_str.encode_utf16().chain([0]).collect();
            let imm = unsafe { enumerator.GetDevice(PCWSTR(wide.as_ptr())).ok()? };
            let dev = Device::from_immdevice(imm).ok()?;
            if dev.get_direction() != dir {
                return None;
            }
            if dev.get_state().ok()? != wasapi::DeviceState::Active {
                return None;
            }
            Some(dev)
        } else {
            wasapi::get_default_device_for_role(&dir, &Role::Multimedia).ok()
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn start_capture(
        &mut self,
        device_id: Option<&str>,
        gen: u64,
        capture_gen: Arc<AtomicU64>,
        engine_queue: Arc<Mutex<Option<Arc<BoundedAudioQueue>>>>,
        playback_ring: Arc<Mutex<Option<PlaybackRing>>>,
        recorder_sink: Arc<Mutex<Option<RecorderSink>>>,
        peak_bits: Arc<AtomicU32>,
        session_clock: Instant,
        fault_tx: mpsc::UnboundedSender<u64>,
        require_first_frame: bool,
    ) -> Result<CaptureStartedInfo, CaptureStartError> {
        self.stop_capture();

        let stop_flag = Arc::new(AtomicBool::new(false));
        let stop_clone = stop_flag.clone();
        let (init_tx, init_rx) =
            std_mpsc::sync_channel::<Result<CaptureStartedInfo, CaptureStartError>>(1);
        let (first_tx, first_rx) = std_mpsc::sync_channel::<()>(1);
        let target_id = device_id.map(str::to_string);

        let join = thread::Builder::new()
            .name("ali-wasapi-capture".to_string())
            .spawn(move || {
                run_capture_thread(
                    target_id,
                    gen,
                    capture_gen,
                    stop_clone,
                    engine_queue,
                    playback_ring,
                    recorder_sink,
                    peak_bits,
                    session_clock,
                    init_tx,
                    first_tx,
                    fault_tx,
                );
            })
            .map_err(|_| CaptureStartError::OpenFailed)?;

        self.capture = Some(RunningCaptureHandle {
            stop_flag,
            join: Some(join),
        });

        let info = match init_rx.recv_timeout(Duration::from_secs(3)) {
            Ok(Ok(info)) => info,
            Ok(Err(e)) => {
                self.stop_capture();
                return Err(e);
            }
            Err(_) => {
                self.stop_capture();
                return Err(CaptureStartError::OpenFailed);
            }
        };

        // 통역 시작 시에만 첫 오디오 프레임 2초 타임아웃을 검사한다.
        // 대기 중 패스스루 모드에서는 무음 상태여도 캡처를 유지해 소리가 들어오는 즉시 재생한다.
        if require_first_frame && first_rx.recv_timeout(Duration::from_secs(2)).is_err() {
            self.stop_capture();
            return Err(CaptureStartError::SilentTimeout);
        }

        Ok(info)
    }

    fn stop_capture(&mut self) {
        if let Some(mut handle) = self.capture.take() {
            handle.stop_flag.store(true, Ordering::Release);
            if let Some(join) = handle.join.take() {
                let _ = join.join();
            }
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn start_playback(
        &mut self,
        device_id: Option<&str>,
        format: AudioFormat,
        wave_format: WaveFormat,
        gen: u64,
        playback_gen: Arc<AtomicU64>,
        playback_ring: Arc<Mutex<Option<PlaybackRing>>>,
        overflows: Arc<AtomicU64>,
        fault_tx: mpsc::UnboundedSender<u64>,
    ) -> Result<PlaybackStartedInfo, ()> {
        self.stop_playback(false);

        if let Ok(mut guard) = playback_ring.lock() {
            *guard = Some(PlaybackRing::new(&format, overflows));
        }

        let stop_flag = Arc::new(AtomicBool::new(false));
        let fade_out_flag = Arc::new(AtomicBool::new(false));
        let stop_clone = stop_flag.clone();
        let fade_clone = fade_out_flag.clone();
        let (init_tx, init_rx) = std_mpsc::sync_channel::<Result<PlaybackStartedInfo, ()>>(1);
        let target_id = device_id.map(str::to_string);

        let join = thread::Builder::new()
            .name("ali-wasapi-playback".to_string())
            .spawn(move || {
                run_playback_thread(
                    target_id,
                    format,
                    wave_format,
                    gen,
                    playback_gen,
                    stop_clone,
                    fade_clone,
                    playback_ring,
                    init_tx,
                    fault_tx,
                );
            })
            .map_err(|_| ())?;

        self.playback = Some(RunningPlaybackHandle {
            stop_flag,
            fade_out_flag,
            join: Some(join),
        });

        match init_rx.recv_timeout(Duration::from_secs(3)) {
            Ok(Ok(info)) => Ok(info),
            _ => {
                self.stop_playback(false);
                Err(())
            }
        }
    }

    fn stop_playback(&mut self, fade: bool) {
        if let Some(mut handle) = self.playback.take() {
            if fade {
                handle.fade_out_flag.store(true, Ordering::Release);
                thread::sleep(Duration::from_millis(FADE_DURATION_MS + 20));
            }
            handle.stop_flag.store(true, Ordering::Release);
            if let Some(join) = handle.join.take() {
                let _ = join.join();
            }
        }
    }
}

fn list_direction_devices(dir: &Direction) -> Vec<AudioDeviceDto> {
    let default_id = wasapi::get_default_device_for_role(dir, &Role::Multimedia)
        .ok()
        .and_then(|d| d.get_id().ok());
    let Ok(collection) = DeviceCollection::new(dir) else {
        return Vec::new();
    };
    let mut out = Vec::new();
    for item in &collection {
        if let Ok(dev) = item {
            if let Ok(id) = dev.get_id() {
                let name = dev.get_friendlyname().unwrap_or_else(|_| id.clone());
                let is_default = default_id.as_deref() == Some(id.as_str());
                out.push(AudioDeviceDto {
                    id,
                    name,
                    is_default,
                });
            }
        }
    }
    out
}

fn waveformat_to_audio_format(wf: &WaveFormat) -> Option<AudioFormat> {
    let sub = wf.get_subformat().ok()?;
    Some(AudioFormat {
        sample_rate: wf.get_samplespersec(),
        channels: wf.get_nchannels(),
        bits_per_sample: wf.get_bitspersample(),
        is_float: sub == SampleType::Float,
    })
}

#[allow(clippy::too_many_arguments)]
fn run_capture_thread(
    device_id: Option<String>,
    gen: u64,
    capture_gen: Arc<AtomicU64>,
    stop_flag: Arc<AtomicBool>,
    engine_queue: Arc<Mutex<Option<Arc<BoundedAudioQueue>>>>,
    playback_ring: Arc<Mutex<Option<PlaybackRing>>>,
    recorder_sink: Arc<Mutex<Option<RecorderSink>>>,
    peak_bits: Arc<AtomicU32>,
    session_clock: Instant,
    init_tx: std_mpsc::SyncSender<Result<CaptureStartedInfo, CaptureStartError>>,
    first_tx: std_mpsc::SyncSender<()>,
    fault_tx: mpsc::UnboundedSender<u64>,
) {
    unsafe {
        if CoInitializeEx(None, COINIT_MULTITHREADED).is_err() {
            let _ = init_tx.send(Err(CaptureStartError::OpenFailed));
            return;
        }
    }
    struct Guard;
    impl Drop for Guard {
        fn drop(&mut self) {
            unsafe {
                CoUninitialize();
            }
        }
    }
    let _g = Guard;

    let Ok(enumerator): windows::core::Result<IMMDeviceEnumerator> =
        (unsafe { CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL) })
    else {
        let _ = init_tx.send(Err(CaptureStartError::OpenFailed));
        return;
    };

    let Some(device) =
        ComWorkerState::try_get_device_on_current_mta(&enumerator, device_id.as_deref(), Direction::Capture)
    else {
        let _ = init_tx.send(Err(CaptureStartError::OpenFailed));
        return;
    };
    let Ok(actual_id) = device.get_id() else {
        let _ = init_tx.send(Err(CaptureStartError::OpenFailed));
        return;
    };
    let actual_name = device
        .get_friendlyname()
        .unwrap_or_else(|_| "캡처 장치".to_string());

    let Ok(mut client) = device.get_iaudioclient() else {
        let _ = init_tx.send(Err(CaptureStartError::OpenFailed));
        return;
    };
    let Ok(wave_format) = client.get_mixformat() else {
        let _ = init_tx.send(Err(CaptureStartError::OpenFailed));
        return;
    };
    let Some(format) = waveformat_to_audio_format(&wave_format) else {
        let _ = init_tx.send(Err(CaptureStartError::OpenFailed));
        return;
    };
    if !format.is_supported() {
        let _ = init_tx.send(Err(CaptureStartError::OpenFailed));
        return;
    }

    if client
        .initialize_client(&wave_format, &Direction::Capture, &build_capture_stream_mode())
        .is_err()
    {
        let _ = init_tx.send(Err(CaptureStartError::OpenFailed));
        return;
    }
    let Ok(event_handle) = client.set_get_eventhandle() else {
        let _ = init_tx.send(Err(CaptureStartError::OpenFailed));
        return;
    };
    let Ok(capture_client) = client.get_audiocaptureclient() else {
        let _ = init_tx.send(Err(CaptureStartError::OpenFailed));
        return;
    };
    let Ok(buffer_frames) = client.get_buffer_size() else {
        let _ = init_tx.send(Err(CaptureStartError::OpenFailed));
        return;
    };
    if client.start_stream().is_err() {
        let _ = init_tx.send(Err(CaptureStartError::OpenFailed));
        return;
    }

    let _ = init_tx.send(Ok(CaptureStartedInfo {
        format: format.clone(),
        wave_format,
        device_id: actual_id,
        device_name: actual_name,
    }));

    let frame_bytes = format.block_align();
    let mut scratch = vec![0u8; (buffer_frames as usize).max(4096) * frame_bytes.max(4)];
    let mut seq = 0u64;
    let mut first_sent = false;

    while !stop_flag.load(Ordering::Acquire) && capture_gen.load(Ordering::Acquire) == gen {
        let _ = event_handle.wait_for_event(100);
        if stop_flag.load(Ordering::Acquire) || capture_gen.load(Ordering::Acquire) != gen {
            break;
        }

        loop {
            match capture_client.get_next_packet_size() {
                Ok(Some(0)) | Ok(None) => break,
                Ok(Some(pkt_frames)) => {
                    let needed = pkt_frames as usize * frame_bytes;
                    if needed > scratch.len() {
                        scratch.resize(needed, 0);
                    }
                    match capture_client.read_from_device(&mut scratch[..needed]) {
                        Ok((frames, flags)) => {
                            if frames == 0 {
                                break;
                            }
                            if !first_sent {
                                first_sent = true;
                                let _ = first_tx.try_send(());
                            }
                            if capture_gen.load(Ordering::Acquire) != gen {
                                break;
                            }
                            let byte_len = frames as usize * frame_bytes;
                            if flags.silent {
                                scratch[..byte_len].fill(0);
                            }
                            let sample_slice = &scratch[..byte_len];
                            let p = peak(sample_slice, &format);
                            peak_bits.store(p.to_bits(), Ordering::Relaxed);

                            if let Ok(mut pb_guard) = playback_ring.try_lock() {
                                if let Some(ring) = pb_guard.as_mut() {
                                    ring.push_bytes(sample_slice);
                                }
                            }

                            if let Ok(q_guard) = engine_queue.try_lock() {
                                if let Some(q) = q_guard.as_ref() {
                                    seq += 1;
                                    let captured_at =
                                        chunk_start(session_clock.elapsed(), byte_len, &format);
                                    q.try_write(AudioChunk {
                                        sequence: seq,
                                        captured_at,
                                        data: sample_slice.to_vec(),
                                    });
                                }
                            }

                            if let Ok(rec_guard) = recorder_sink.try_lock() {
                                if let Some(sink) = rec_guard.as_ref() {
                                    sink.try_push(&format, sample_slice);
                                }
                            }
                        }
                        Err(_) => {
                            if !stop_flag.load(Ordering::Acquire) {
                                let _ = fault_tx.send(gen);
                            }
                            let _ = client.stop_stream();
                            return;
                        }
                    }
                }
                Err(_) => {
                    if !stop_flag.load(Ordering::Acquire) {
                        let _ = fault_tx.send(gen);
                    }
                    let _ = client.stop_stream();
                    return;
                }
            }
        }
    }

    let _ = client.stop_stream();
}

#[allow(clippy::too_many_arguments)]
fn run_playback_thread(
    device_id: Option<String>,
    format: AudioFormat,
    wave_format: WaveFormat,
    gen: u64,
    playback_gen: Arc<AtomicU64>,
    stop_flag: Arc<AtomicBool>,
    fade_out_flag: Arc<AtomicBool>,
    playback_ring: Arc<Mutex<Option<PlaybackRing>>>,
    init_tx: std_mpsc::SyncSender<Result<PlaybackStartedInfo, ()>>,
    fault_tx: mpsc::UnboundedSender<u64>,
) {
    unsafe {
        if CoInitializeEx(None, COINIT_MULTITHREADED).is_err() {
            let _ = init_tx.send(Err(()));
            return;
        }
    }
    struct Guard;
    impl Drop for Guard {
        fn drop(&mut self) {
            unsafe {
                CoUninitialize();
            }
        }
    }
    let _g = Guard;

    let Ok(enumerator): windows::core::Result<IMMDeviceEnumerator> =
        (unsafe { CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL) })
    else {
        let _ = init_tx.send(Err(()));
        return;
    };

    let Some(device) = ComWorkerState::try_get_device_on_current_mta(
        &enumerator,
        device_id.as_deref(),
        Direction::Render,
    ) else {
        let _ = init_tx.send(Err(()));
        return;
    };
    let Ok(actual_id) = device.get_id() else {
        let _ = init_tx.send(Err(()));
        return;
    };
    let actual_name = device
        .get_friendlyname()
        .unwrap_or_else(|_| "재생 장치".to_string());

    let Ok(mut client) = device.get_iaudioclient() else {
        let _ = init_tx.send(Err(()));
        return;
    };
    if client
        .initialize_client(&wave_format, &Direction::Render, &build_playback_stream_mode())
        .is_err()
    {
        let _ = init_tx.send(Err(()));
        return;
    }
    let Ok(event_handle) = client.set_get_eventhandle() else {
        let _ = init_tx.send(Err(()));
        return;
    };
    let Ok(render_client) = client.get_audiorenderclient() else {
        let _ = init_tx.send(Err(()));
        return;
    };
    let Ok(buffer_frames) = client.get_buffer_size() else {
        let _ = init_tx.send(Err(()));
        return;
    };
    if client.start_stream().is_err() {
        let _ = init_tx.send(Err(()));
        return;
    }

    let _ = init_tx.send(Ok(PlaybackStartedInfo {
        device_id: actual_id,
        device_name: actual_name,
    }));

    let frame_bytes = format.block_align();
    let mut out_buf = vec![0u8; (buffer_frames as usize).max(4096) * frame_bytes.max(4)];
    let mut fade = FadeRamp::new(format.sample_rate);

    while !stop_flag.load(Ordering::Acquire) && playback_gen.load(Ordering::Acquire) == gen {
        let _ = event_handle.wait_for_event(100);
        if stop_flag.load(Ordering::Acquire) || playback_gen.load(Ordering::Acquire) != gen {
            break;
        }
        if fade_out_flag.load(Ordering::Acquire) {
            fade.trigger_fade_out();
        }

        let avail = match client.get_available_space_in_frames() {
            Ok(a) => a as usize,
            Err(_) => {
                if !stop_flag.load(Ordering::Acquire) {
                    let _ = fault_tx.send(gen);
                }
                break;
            }
        };
        if avail == 0 {
            continue;
        }

        let needed_bytes = avail * frame_bytes;
        if needed_bytes > out_buf.len() {
            out_buf.resize(needed_bytes, 0);
        }

        let chunk_slice = &mut out_buf[..needed_bytes];
        if let Ok(mut guard) = playback_ring.lock() {
            if let Some(ring) = guard.as_mut() {
                ring.pop_into_read_fully(chunk_slice);
            } else {
                chunk_slice.fill(0);
            }
        } else {
            chunk_slice.fill(0);
        }

        fade.apply_in_place(chunk_slice, &format);
        if render_client.write_to_device(avail, chunk_slice, None).is_err() {
            if !stop_flag.load(Ordering::Acquire) {
                let _ = fault_tx.send(gen);
            }
            break;
        }
    }

    if let Ok(mut guard) = playback_ring.lock() {
        *guard = None;
    }
    let _ = client.stop_stream();
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn playback_uses_events_shared_with_autoconvert_true() {
        match build_playback_stream_mode() {
            StreamMode::EventsShared {
                autoconvert,
                buffer_duration_hns,
            } => {
                assert!(autoconvert);
                assert!(buffer_duration_hns > 0);
            }
            other => panic!("unexpected stream mode: {other:?}"),
        }
    }

    #[test]
    fn playback_ring_counts_overflow_and_fade_ramp_ramps_150ms() {
        let fmt = AudioFormat {
            sample_rate: 1000,
            channels: 1,
            bits_per_sample: 16,
            is_float: false,
        };
        let overflows = Arc::new(AtomicU64::new(0));
        let mut ring = PlaybackRing::new(&fmt, overflows.clone());
        // capacity ~500ms at 1000Hz mono 16-bit = 1000 bytes
        let big = vec![1u8; ring.capacity_bytes + 100];
        ring.push_bytes(&big);
        assert_eq!(overflows.load(Ordering::Relaxed), 1);

        let mut ramp = FadeRamp::new(1000); // 150ms = 150 frames
        let mut frame = vec![0u8; 300 * 2];
        for i in 0..300 {
            let b = 1000i16.to_le_bytes();
            frame[i * 2] = b[0];
            frame[i * 2 + 1] = b[1];
        }
        ramp.apply_in_place(&mut frame, &fmt);
        let first = i16::from_le_bytes([frame[0], frame[1]]);
        let end = i16::from_le_bytes([frame[299 * 2], frame[299 * 2 + 1]]);
        assert!(first < 20);
        assert_eq!(end, 1000);
    }
}
