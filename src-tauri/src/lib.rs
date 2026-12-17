pub mod audio;
pub mod captions;
pub mod commands;
pub mod engines;
pub mod glossary;
pub mod ipc;
pub mod logging;
pub mod minutes;
pub mod secrets;
pub mod settings;
pub mod validation;

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, RwLock};
use std::time::Duration;

use tauri::{Emitter, Manager, WindowEvent};
use tokio::sync::mpsc;

use crate::audio::devices::DeviceEvent;
use crate::audio::session::{AudioSession, SessionEvent};
use crate::audio::wasapi_io::ComAudioWorker;
use crate::captions::{CaptionApplyOutcome, CaptionRow, CaptionStore};
use crate::engines::BoxFuture;
use crate::glossary::GlossaryReplacer;
use crate::ipc::{
    CaptionResetEventDto, CaptionRowDto, CaptionUpsertEventDto, SessionNoticeEventDto,
};
use crate::minutes::coordinator::{MinutesAutoSaveResult, MinutesCoordinator};
use crate::secrets::{SecretStore, WindowsCredentialStore};
use crate::settings::{AppSettings, LoadedSettingsState, SettingsStore};

pub const SINGLE_INSTANCE_MUTEX_NAME: &str = "Local\\AutoLanguageInterpreter.SingleInstance";
const SHUTDOWN_TIMEOUT: Duration = Duration::from_secs(12);

/// Win32 단일 인스턴스 뮤텍스 핸들 래퍼. `AppState`에 프로세스 종료 시까지 상주한다.
pub struct MutexGuardHandle {
    #[cfg(windows)]
    handle: windows::Win32::Foundation::HANDLE,
}

#[cfg(windows)]
unsafe impl Send for MutexGuardHandle {}
#[cfg(windows)]
unsafe impl Sync for MutexGuardHandle {}

#[cfg(windows)]
impl Drop for MutexGuardHandle {
    fn drop(&mut self) {
        unsafe {
            let _ = windows::Win32::Foundation::CloseHandle(self.handle);
        }
    }
}

/// 지정 이름의 Win32 Named Mutex를 획득한다.
/// 이미 다른 프로세스/인스턴스가 소유 중이면(`ERROR_ALREADY_EXISTS`) 즉시 닫고 `Ok(None)` 반환.
#[cfg(windows)]
pub fn try_acquire_single_instance_mutex(name: &str) -> Result<Option<MutexGuardHandle>, String> {
    use windows::core::PCWSTR;
    use windows::Win32::Foundation::{CloseHandle, GetLastError, ERROR_ALREADY_EXISTS};
    use windows::Win32::System::Threading::CreateMutexW;

    let wide: Vec<u16> = name.encode_utf16().chain([0]).collect();
    unsafe {
        let handle = CreateMutexW(None, false, PCWSTR(wide.as_ptr()))
            .map_err(|e| format!("CreateMutexW 실패: {e}"))?;
        let last_err = GetLastError();
        if last_err == ERROR_ALREADY_EXISTS {
            let _ = CloseHandle(handle);
            return Ok(None);
        }
        Ok(Some(MutexGuardHandle { handle }))
    }
}

#[cfg(windows)]
fn show_already_running_notice() {
    use windows::core::w;
    use windows::Win32::UI::WindowsAndMessaging::{MessageBoxW, MB_ICONINFORMATION, MB_OK};

    unsafe {
        MessageBoxW(
            None,
            w!("Auto Language Interpreter (ALI)가 이미 실행 중입니다."),
            w!("Auto Language Interpreter (ALI)"),
            MB_OK | MB_ICONINFORMATION,
        );
    }
}

pub struct SettingsRuntime {
    pub settings: AppSettings,
    pub persisted_engine_id: String,
    pub defer_save: bool,
    pub legacy_engine_fallback: Option<String>,
}

pub struct AppState {
    pub settings_store: SettingsStore,
    pub settings: Mutex<SettingsRuntime>,
    pub glossary: RwLock<Arc<GlossaryReplacer>>,
    pub secrets: Arc<dyn SecretStore>,
    pub captions: Mutex<CaptionStore>,
    pub minutes: Mutex<MinutesCoordinator>,
    pub session: Arc<AudioSession>,
    pub worker: Arc<ComAudioWorker>,
    pub is_bar_mode: AtomicBool,
    pub shutting_down: AtomicBool,
    pub single_instance: Mutex<Option<MutexGuardHandle>>,
    pub initial_notices: Mutex<Vec<String>>,
}

impl AppState {
    pub fn settings_snapshot(&self) -> AppSettings {
        self.settings
            .lock()
            .map(|g| g.settings.clone())
            .unwrap_or_default()
    }

    pub fn glossary_replacer(&self) -> Arc<GlossaryReplacer> {
        self.glossary
            .read()
            .map(|g| g.clone())
            .unwrap_or_else(|_| Arc::new(GlossaryReplacer::default()))
    }

    pub fn refresh_glossary(&self, settings: &AppSettings) {
        let next = Arc::new(GlossaryReplacer::from_entries(&settings.glossary_entries));
        if let Ok(mut g) = self.glossary.write() {
            *g = next;
        }
    }

    pub fn caption_rows_cloned(&self) -> Vec<CaptionRow> {
        self.captions
            .lock()
            .map(|c| c.rows().to_vec())
            .unwrap_or_default()
    }

    pub fn caption_rows_dto(&self) -> Vec<CaptionRowDto> {
        self.captions
            .lock()
            .map(|c| c.rows().iter().map(CaptionRow::to_dto).collect())
            .unwrap_or_default()
    }

    pub fn take_initial_notices(&self) -> Vec<String> {
        self.initial_notices
            .lock()
            .map(|mut g| std::mem::take(&mut *g))
            .unwrap_or_default()
    }

    pub fn run_end_live_session_auto_save(&self) -> MinutesAutoSaveResult {
        let settings = self.settings_snapshot();
        let rows = self.caption_rows_cloned();
        let is_bar = self.is_bar_mode.load(Ordering::Acquire);
        match self.minutes.lock() {
            Ok(mut m) => m.end_live_session_auto_save(&settings, &rows, is_bar),
            Err(_) => MinutesAutoSaveResult {
                succeeded: false,
                saved: false,
                requires_bar_exit: false,
                save_result: None,
                notice: None,
            },
        }
    }
}

/// 종료 수명주기 추상화 (단위 테스트에서 순차/타임아웃 검증 가능).
pub trait ShutdownOps: Send + Sync {
    fn restore_pending(&self) -> BoxFuture<'_, Result<bool, String>>;
    fn save_pending_settings(&self);
    fn request_stop_cancel(&self);
    fn stop_session_under_gate(&self) -> BoxFuture<'_, ()>;
    fn finalize_open_rows_and_auto_save(&self);
    fn shutdown_worker(&self) -> BoxFuture<'_, ()>;
    fn release_mutex(&self);
}

impl ShutdownOps for AppState {
    fn restore_pending(&self) -> BoxFuture<'_, Result<bool, String>> {
        Box::pin(async move { self.session.restore_pending_output().await })
    }

    fn save_pending_settings(&self) {
        if let Ok(rt) = self.settings.lock() {
            if !rt.defer_save {
                let _ = self
                    .settings_store
                    .save(&rt.settings, &rt.persisted_engine_id);
            }
        }
    }

    fn request_stop_cancel(&self) {
        self.session.request_stop_cancel();
    }

    fn stop_session_under_gate(&self) -> BoxFuture<'_, ()> {
        Box::pin(async move {
            let _ = self.session.stop().await;
        })
    }

    fn finalize_open_rows_and_auto_save(&self) {
        if let Ok(mut c) = self.captions.lock() {
            let _ = c.finalize_open_rows();
        }
        let _ = self.run_end_live_session_auto_save();
    }

    fn shutdown_worker(&self) -> BoxFuture<'_, ()> {
        Box::pin(async move {
            self.worker.shutdown().await;
        })
    }

    fn release_mutex(&self) {
        if let Ok(mut guard) = self.single_instance.lock() {
            *guard = None;
        }
    }
}

/// `WindowEvent::CloseRequested` 엄격 종료 순서:
/// 1) `restore_pending()` 최우선 실행
/// 2) 보류 설정 저장 (`defer_save == false`일 때만)
/// 3) `session_gate` 하 타임아웃(`12초`) 세션 정지 + 오픈 행 `Interrupted` 확정 + 1회 자동 저장(타임아웃 시에도 자동 저장 수행)
/// 4) 워커/뮤텍스 해제
pub async fn execute_shutdown_sequence(ops: &dyn ShutdownOps, timeout: Duration) {
    // 1순위: 원래 Windows 기본 출력 복원
    let _ = ops.restore_pending().await;

    // 2순위: 보류 설정 저장
    ops.save_pending_settings();

    // 3순위: 세션 정지(12초 타임아웃) + 오픈 행 Interrupted + 1회 자동 저장(타임아웃 시에도 반드시 수행)
    ops.request_stop_cancel();
    let stopped_in_time = tokio::time::timeout(timeout, ops.stop_session_under_gate())
        .await
        .is_ok();
    ops.finalize_open_rows_and_auto_save();

    if stopped_in_time {
        ops.shutdown_worker().await;
    }

    // 4순위: 단일 인스턴스 뮤텍스 해제
    ops.release_mutex();
}

pub fn run() {
    #[cfg(windows)]
    let mutex_handle = match try_acquire_single_instance_mutex(SINGLE_INSTANCE_MUTEX_NAME) {
        Ok(Some(h)) => h,
        Ok(None) => {
            show_already_running_notice();
            return;
        }
        Err(_) => {
            return;
        }
    };

    let log_path = logging::init_logging();
    tracing::info!(
        version = env!("CARGO_PKG_VERSION"),
        log_path = ?log_path,
        "ALI starting"
    );

    let (dev_tx, mut dev_rx) = mpsc::unbounded_channel::<DeviceEvent>();
    let worker = Arc::new(
        ComAudioWorker::spawn(dev_tx).expect("COM MTA 오디오 워커를 시작할 수 없습니다."),
    );

    // 지난 비정상 종료 잔여 오디오 복구 시도
    let _ = tauri::async_runtime::block_on(worker.restore_pending());

    let settings_store = SettingsStore::new(SettingsStore::default_path());
    let LoadedSettingsState {
        settings,
        persisted_engine_id,
        defer_save,
        legacy_engine_fallback,
    } = settings_store.load();

    let mut initial_notices = Vec::new();
    if let Some(legacy_id) = &legacy_engine_fallback {
        initial_notices.push(format!(
            "이전에 사용하던 '{legacy_id}' 엔진은 이 버전에서 지원되지 않아 가짜 엔진으로 전환되었습니다."
        ));
    }

    let secrets: Arc<dyn SecretStore> = Arc::new(WindowsCredentialStore::new());
    let (session_ev_tx, mut session_ev_rx) = mpsc::unbounded_channel::<SessionEvent>();
    let (session, cap_fault_rx, pb_fault_rx, eng_fault_rx) = AudioSession::new(
        worker.clone(),
        secrets.clone(),
        settings.clone(),
        session_ev_tx,
    );

    let initial_glossary = Arc::new(GlossaryReplacer::from_entries(&settings.glossary_entries));
    let state = Arc::new(AppState {
        settings_store,
        settings: Mutex::new(SettingsRuntime {
            settings,
            persisted_engine_id,
            defer_save,
            legacy_engine_fallback,
        }),
        glossary: RwLock::new(initial_glossary),
        secrets,
        captions: Mutex::new(CaptionStore::new()),
        minutes: Mutex::new(MinutesCoordinator::new()),
        session: session.clone(),
        worker,
        is_bar_mode: AtomicBool::new(false),
        shutting_down: AtomicBool::new(false),
        single_instance: Mutex::new(Some(mutex_handle)),
        initial_notices: Mutex::new(initial_notices),
    });

    tauri::Builder::default()
        .plugin(tauri_plugin_dialog::init())
        .plugin(tauri_plugin_opener::init())
        .manage(state.clone())
        .setup(move |app| {
            // 백그라운드 비동기 브리지 태스크들 기동 (Tauri tokio runtime 사용)
            let app_handle = app.handle().clone();
            let sess_for_faults = session.clone();
            tauri::async_runtime::spawn(async move {
                sess_for_faults.spawn_fault_listeners(cap_fault_rx, pb_fault_rx, eng_fault_rx);
            });

            // 부팅 시 출력 모드가 Both/SpeakerOnly면 통역 시작 전에도 원음 패스스루를 즉시 시작
            let sess_for_passthrough = session.clone();
            tauri::async_runtime::spawn(async move {
                sess_for_passthrough.sync_idle_passthrough(true).await;
            });

            // 세션 자막/상태/알림 -> 전역 Tauri Event 브리지
            let app_ev = app_handle.clone();
            let state_ev = state.clone();
            tauri::async_runtime::spawn(async move {
                while let Some(ev) = session_ev_rx.recv().await {
                    match ev {
                        SessionEvent::Caption(mut update) => {
                            let replacer = state_ev.glossary_replacer();
                            if !replacer.is_empty() {
                                for seg in &mut update.segments {
                                    replacer.apply_to_segment(seg);
                                }
                            }
                            let outcome = state_ev
                                .captions
                                .lock()
                                .ok()
                                .and_then(|mut c| c.apply(update).ok());
                            match outcome {
                                Some(CaptionApplyOutcome::Upserted { revision, rows }) => {
                                    let _ = app_ev.emit(
                                        "caption:upsert",
                                        CaptionUpsertEventDto {
                                            revision,
                                            rows: rows.iter().map(CaptionRow::to_dto).collect(),
                                        },
                                    );
                                }
                                Some(CaptionApplyOutcome::Reset { revision, rows }) => {
                                    let viewing = state_ev
                                        .minutes
                                        .lock()
                                        .map(|m| m.is_viewing_loaded_minutes())
                                        .unwrap_or(false);
                                    let _ = app_ev.emit(
                                        "caption:reset",
                                        CaptionResetEventDto {
                                            revision,
                                            rows: rows.iter().map(CaptionRow::to_dto).collect(),
                                            is_viewing_loaded_minutes: viewing,
                                        },
                                    );
                                }
                                _ => {}
                            }
                        }
                        SessionEvent::EngineStopped => {
                            let finalized = state_ev
                                .captions
                                .lock()
                                .ok()
                                .and_then(|mut c| c.finalize_open_rows());
                            if let Some((revision, rows)) = finalized {
                                let _ = app_ev.emit(
                                    "caption:upsert",
                                    CaptionUpsertEventDto {
                                        revision,
                                        rows: rows.iter().map(CaptionRow::to_dto).collect(),
                                    },
                                );
                            }
                        }
                        SessionEvent::Notice(message) => {
                            let _ = app_ev.emit(
                                "session:notice",
                                SessionNoticeEventDto { message },
                            );
                        }
                    }
                }
            });

            // COM IMMNotificationClient 장치 변경 -> AudioSession + devices:changed 이벤트
            let app_dev = app_handle.clone();
            let state_dev = state.clone();
            tauri::async_runtime::spawn(async move {
                while let Some(dev_ev) = dev_rx.recv().await {
                    match dev_ev {
                        DeviceEvent::DeviceChanged(change) => {
                            state_dev.session.handle_device_change(change).await;
                        }
                        DeviceEvent::DefaultMultimediaChanged => {
                            state_dev.session.handle_default_device_changed().await;
                        }
                    }
                    let devices = state_dev.session.list_devices().await;
                    let _ = app_dev.emit("devices:changed", devices);
                }
            });

            // 100ms 텔레메트리 브로드캐스트 태스크
            let app_tel = app_handle.clone();
            let state_tel = state.clone();
            tauri::async_runtime::spawn(async move {
                let mut ticker = tokio::time::interval(Duration::from_millis(100));
                loop {
                    ticker.tick().await;
                    if state_tel.shutting_down.load(Ordering::Acquire) {
                        break;
                    }
                    let snap = state_tel.settings_snapshot();
                    let tel = state_tel
                        .session
                        .get_telemetry(&snap.engine_id, &snap.remote_server_url);
                    let _ = app_tel.emit("session:telemetry", tel);
                }
            });

            Ok(())
        })
        .on_window_event(|window, event| {
            if let WindowEvent::CloseRequested { api, .. } = event {
                let label = window.label();
                if label == "glossary" {
                    api.prevent_close();
                    let _ = window.hide();
                    return;
                }
                if label != "main" && label != "caption-bar" {
                    return;
                }
                api.prevent_close();
                let app_handle = window.app_handle().clone();
                if let Some(gloss) = app_handle.get_webview_window("glossary") {
                    let _ = gloss.hide();
                }
                let state = app_handle.state::<Arc<AppState>>().inner().clone();
                if state.shutting_down.swap(true, Ordering::SeqCst) {
                    return;
                }
                tauri::async_runtime::spawn(async move {
                    tracing::info!("window close requested; running shutdown sequence");
                    execute_shutdown_sequence(&*state, SHUTDOWN_TIMEOUT).await;
                    tracing::info!("shutdown sequence complete; exiting");
                    app_handle.exit(0);
                });
            }
        })
        .invoke_handler(tauri::generate_handler![
            commands::get_bootstrap_state,
            commands::update_settings,
            commands::set_secret,
            commands::delete_secret,
            commands::get_secret_status,
            commands::refresh_audio_devices,
            commands::respond_audio_routing,
            commands::open_vbcable_download,
            commands::start_session,
            commands::stop_session,
            commands::set_output_mode,
            commands::set_languages,
            commands::pick_minutes_folder,
            commands::open_meeting_folder,
            commands::pick_and_check_minutes_save,
            commands::confirm_save_minutes,
            commands::pick_and_open_minutes,
            commands::pick_and_export_excel,
            commands::enter_caption_bar,
            commands::exit_caption_bar,
            commands::preview_caption_bar_height,
            commands::set_caption_bar_height,
            commands::set_caption_bar_pin,
            commands::sync_caption_bar_bounds,
            commands::open_glossary_window,
            commands::apply_glossary_to_current_captions,
        ])
        .run(tauri::generate_context!())
        .expect("error while running tauri application");
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    #[cfg(windows)]
    fn single_instance_mutex_blocks_second_acquire_until_dropped() {
        let name = format!("Local\\ALI_Test_Mutex_{}", uuid::Uuid::new_v4());
        let first = try_acquire_single_instance_mutex(&name).unwrap();
        assert!(first.is_some());

        // 동일 이름 재획득 시 ERROR_ALREADY_EXISTS로 None 반환
        let second = try_acquire_single_instance_mutex(&name).unwrap();
        assert!(second.is_none());

        drop(first);
        // 해제 후에는 다시 획득 가능
        let third = try_acquire_single_instance_mutex(&name).unwrap();
        assert!(third.is_some());
    }

    struct MockShutdownOps {
        log: Mutex<Vec<&'static str>>,
        stop_delay: Duration,
    }

    impl ShutdownOps for MockShutdownOps {
        fn restore_pending(&self) -> BoxFuture<'_, Result<bool, String>> {
            Box::pin(async move {
                self.log.lock().unwrap().push("1_restore_pending");
                Ok(true)
            })
        }

        fn save_pending_settings(&self) {
            self.log.lock().unwrap().push("2_save_settings");
        }

        fn request_stop_cancel(&self) {
            self.log.lock().unwrap().push("3_request_cancel");
        }

        fn stop_session_under_gate(&self) -> BoxFuture<'_, ()> {
            let delay = self.stop_delay;
            Box::pin(async move {
                tokio::time::sleep(delay).await;
                self.log.lock().unwrap().push("4_stop_completed");
            })
        }

        fn finalize_open_rows_and_auto_save(&self) {
            self.log
                .lock()
                .unwrap()
                .push("5_finalize_interrupted_and_autosave");
        }

        fn shutdown_worker(&self) -> BoxFuture<'_, ()> {
            Box::pin(async move {
                self.log.lock().unwrap().push("6_shutdown_worker");
            })
        }

        fn release_mutex(&self) {
            self.log.lock().unwrap().push("7_release_mutex");
        }
    }

    #[tokio::test]
    async fn shutdown_sequence_runs_restore_first_and_autosaves_even_on_timeout() {
        // 1) 정상 종료 순서
        let fast = MockShutdownOps {
            log: Mutex::new(Vec::new()),
            stop_delay: Duration::from_millis(5),
        };
        execute_shutdown_sequence(&fast, Duration::from_millis(200)).await;
        assert_eq!(
            *fast.log.lock().unwrap(),
            vec![
                "1_restore_pending",
                "2_save_settings",
                "3_request_cancel",
                "4_stop_completed",
                "5_finalize_interrupted_and_autosave",
                "6_shutdown_worker",
                "7_release_mutex",
            ]
        );

        // 2) 타임아웃 시에도 restore_pending 1순위 + 오픈 행 Interrupted & 자동 저장 반드시 수행
        let slow = MockShutdownOps {
            log: Mutex::new(Vec::new()),
            stop_delay: Duration::from_secs(5),
        };
        execute_shutdown_sequence(&slow, Duration::from_millis(30)).await;
        assert_eq!(
            *slow.log.lock().unwrap(),
            vec![
                "1_restore_pending",
                "2_save_settings",
                "3_request_cancel",
                "5_finalize_interrupted_and_autosave",
                "7_release_mutex",
            ]
        );
    }
}
