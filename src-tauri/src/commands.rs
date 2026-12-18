use std::path::{Path, PathBuf};
use std::sync::atomic::Ordering;
use std::sync::Arc;

use chrono::Utc;
use tauri::{AppHandle, Emitter, Manager, PhysicalPosition, PhysicalSize, State};
use tauri_plugin_dialog::{DialogExt, FilePath};
use tauri_plugin_opener::OpenerExt;
use tokio::sync::oneshot;

use crate::audio::session::AudioNotices;
use crate::engines::{EngineIds, EnginePreflight, EngineTransmission};
use crate::ipc::{
    ActionResultDto, AudioDevicesDto, BootstrapDto, CaptionBarModeEventDto, CaptionResetEventDto,
    CaptionUpsertEventDto, ManualSaveCheckDto, OutputMode, SecretStatusDto, SessionNoticeEventDto,
    SettingsPatchDto, SettingsUpdatedEventDto,
};
use crate::minutes::coordinator::{
    EMPTY_EXPORT_NOTICE, EMPTY_SAVE_NOTICE, OPEN_BLOCKED_WHILE_RUNNING_NOTICE,
};
use crate::minutes::{
    build_default_prefix, display_resolved_minutes_dir, fallback_documents_minutes_dir,
    resolve_minutes_directory,
};
use crate::secrets::{KEY_REMOTE_SERVER_TOKEN, KEY_SONIOX_API};
use crate::settings::apply_settings_patch;
use crate::validation::{
    clamp_bar_height, is_valid_remote_token, try_normalize_language_hint,
    try_normalize_target_language, validate_soniox_key, EMPTY_REMOTE_TOKEN, INVALID_REMOTE_TOKEN,
};
use crate::AppState;

const VBCABLE_DOWNLOAD_URL: &str = "https://vb-audio.com/Cable/";
const KEY_STORE_FAILED: &str =
    "키 저장소에 접근하지 못했습니다 — Windows 자격 증명 관리자를 확인하세요.";

// 주의: commands.rs에는 #[tracing::instrument]를 절대 사용하지 않는다 (시크릿/PII 로깅 차단).

fn emit_notice(app: &AppHandle, message: impl Into<String>) {
    let _ = app.emit(
        "session:notice",
        SessionNoticeEventDto {
            message: message.into(),
        },
    );
}

fn emit_settings_updated(app: &AppHandle, state: &AppState) {
    let snap = state.settings_snapshot();
    let active_engine_id = state
        .session
        .get_telemetry(&snap.engine_id, &snap.remote_server_url)
        .engine_id;
    let transmit = EngineTransmission::status_text(
        active_engine_id.as_deref(),
        Some(&snap.engine_id),
        state.session.is_running(),
        Some(&snap.remote_server_url),
    );
    let resolved_dir = display_resolved_minutes_dir(snap.minutes_folder_path.as_deref());
    let _ = app.emit(
        "settings:updated",
        SettingsUpdatedEventDto {
            settings: snap.to_dto(),
            resolved_minutes_dir: resolved_dir,
            transmit_status_text: transmit,
        },
    );
}

fn secret_status(state: &AppState) -> SecretStatusDto {
    let has_soniox = state.secrets.exists(KEY_SONIOX_API).unwrap_or(false);
    let has_remote = state.secrets.exists(KEY_REMOTE_SERVER_TOKEN).unwrap_or(false);
    SecretStatusDto {
        has_soniox_key: has_soniox,
        has_remote_token: has_remote,
    }
}

fn resolve_dialog_initial_dir(state: &AppState) -> Option<PathBuf> {
    let snap = state.settings_snapshot();
    if let Ok(resolved) = resolve_minutes_directory(snap.minutes_folder_path.as_deref()) {
        if resolved.path.is_dir() {
            return Some(resolved.path);
        }
    }
    let fb = fallback_documents_minutes_dir();
    if fb.is_dir() {
        return Some(fb);
    }
    None
}

async fn pick_folder_async(app: &AppHandle, initial: Option<PathBuf>) -> Option<PathBuf> {
    let (tx, rx) = oneshot::channel::<Option<FilePath>>();
    let mut builder = app.dialog().file().set_title("회의록 저장 폴더 선택");
    if let Some(dir) = initial {
        builder = builder.set_directory(dir);
    }
    builder.pick_folder(move |res| {
        let _ = tx.send(res);
    });
    rx.await
        .ok()
        .flatten()
        .and_then(|fp| fp.into_path().ok())
}

async fn pick_open_file_async(app: &AppHandle, initial: Option<PathBuf>) -> Option<PathBuf> {
    let (tx, rx) = oneshot::channel::<Option<FilePath>>();
    let mut builder = app
        .dialog()
        .file()
        .set_title("회의록 열기")
        .add_filter("텍스트 파일", &["txt"]);
    if let Some(dir) = initial {
        builder = builder.set_directory(dir);
    }
    builder.pick_file(move |res| {
        let _ = tx.send(res);
    });
    rx.await
        .ok()
        .flatten()
        .and_then(|fp| fp.into_path().ok())
}

async fn pick_save_file_async(
    app: &AppHandle,
    title: &str,
    filter_name: &str,
    ext: &str,
    default_name: &str,
    initial: Option<PathBuf>,
) -> Option<PathBuf> {
    let (tx, rx) = oneshot::channel::<Option<FilePath>>();
    let mut builder = app
        .dialog()
        .file()
        .set_title(title)
        .add_filter(filter_name, &[ext])
        .set_file_name(default_name);
    if let Some(dir) = initial {
        builder = builder.set_directory(dir);
    }
    builder.save_file(move |res| {
        let _ = tx.send(res);
    });
    rx.await
        .ok()
        .flatten()
        .and_then(|fp| fp.into_path().ok())
}

#[cfg(windows)]
fn apply_caption_bar_rect_atomic(
    bar: &tauri::WebviewWindow,
    x: i32,
    y: i32,
    w: u32,
    h: u32,
) {
    use windows::Win32::Foundation::HWND;
    use windows::Win32::UI::WindowsAndMessaging::{
        SetWindowPos, SWP_NOACTIVATE, SWP_NOZORDER,
    };

    if let Ok(raw_hwnd) = bar.hwnd() {
        let hwnd = HWND(raw_hwnd.0);
        let w_i32 = i32::try_from(w).unwrap_or(i32::MAX);
        let h_i32 = i32::try_from(h).unwrap_or(i32::MAX);
        let res = unsafe {
            SetWindowPos(
                hwnd,
                None,
                x,
                y,
                w_i32,
                h_i32,
                SWP_NOZORDER | SWP_NOACTIVATE,
            )
        };
        if res.is_ok() {
            return;
        }
    }
    let _ = bar.set_position(PhysicalPosition::new(x, y));
    let _ = bar.set_size(PhysicalSize::new(w, h));
}

#[cfg(not(windows))]
fn apply_caption_bar_rect_atomic(
    bar: &tauri::WebviewWindow,
    x: i32,
    y: i32,
    w: u32,
    h: u32,
) {
    let _ = bar.set_position(PhysicalPosition::new(x, y));
    let _ = bar.set_size(PhysicalSize::new(w, h));
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct CaptionBarRect {
    x: i32,
    y: i32,
    w: u32,
    h: u32,
}

/// 순수 함수: 자막바 물리 좌표·크기를 계산한다.
/// - `pinned == true`이거나 최초 진입(`!visible`)이면 작업 영역 하단에 폭 전체로 도킹한다.
/// - `pinned == false && visible`이면 현재 창 하단(`bottom`)을 고정한 채 위쪽 경계만 늘리되,
///   작업 영역 상단(`work_y`)을 넘지 않도록 높이를 함께 클램핑해 하단 앵커가 밀리지 않게 한다.
fn compute_caption_bar_rect(
    work_x: i32,
    work_y: i32,
    work_w: u32,
    work_h: u32,
    phys_h: u32,
    pinned: bool,
    visible: bool,
    current_bounds: Option<(i32, i32, u32, u32)>,
) -> CaptionBarRect {
    let work_h_i32 = i32::try_from(work_h).unwrap_or(i32::MAX);
    let max_work_h = work_h.max(1);
    let desired_h = phys_h.clamp(1, max_work_h);

    if pinned || !visible {
        let desired_h_i32 = i32::try_from(desired_h).unwrap_or(i32::MAX);
        return CaptionBarRect {
            x: work_x,
            y: work_y.saturating_add(work_h_i32.saturating_sub(desired_h_i32)),
            w: work_w,
            h: desired_h,
        };
    }

    if let Some((cur_x, cur_y, cur_w, cur_h)) = current_bounds {
        let cur_h_i32 = i32::try_from(cur_h).unwrap_or(i32::MAX);
        let bottom = cur_y.saturating_add(cur_h_i32);
        let available_above = bottom.saturating_sub(work_y).max(1) as u32;
        let clamped_h = desired_h.min(available_above).max(1);
        let clamped_h_i32 = i32::try_from(clamped_h).unwrap_or(i32::MAX);
        return CaptionBarRect {
            x: cur_x,
            y: bottom.saturating_sub(clamped_h_i32),
            w: cur_w.max(1),
            h: clamped_h,
        };
    }

    let desired_h_i32 = i32::try_from(desired_h).unwrap_or(i32::MAX);
    CaptionBarRect {
        x: work_x,
        y: work_y.saturating_add(work_h_i32.saturating_sub(desired_h_i32)),
        w: work_w,
        h: desired_h,
    }
}

fn dock_caption_bar_window(
    app: &AppHandle,
    logical_height: f64,
    pinned: bool,
    apply_pin: bool,
) -> Result<f64, String> {
    let bar = app
        .get_webview_window("caption-bar")
        .ok_or_else(|| "자막바 창을 찾을 수 없습니다.".to_string())?;
    let main_win = app.get_webview_window("main");
    let visible = bar.is_visible().unwrap_or(false);

    let monitor = if visible {
        bar.current_monitor()
            .ok()
            .flatten()
            .or_else(|| main_win.as_ref().and_then(|w| w.current_monitor().ok().flatten()))
    } else {
        main_win
            .as_ref()
            .and_then(|w| w.current_monitor().ok().flatten())
            .or_else(|| bar.current_monitor().ok().flatten())
    }
    .or_else(|| app.primary_monitor().ok().flatten())
    .ok_or_else(|| "모니터 정보를 확인할 수 없습니다.".to_string())?;

    let scale = monitor.scale_factor();
    let work_area = monitor.work_area();
    let clamped_h = clamp_bar_height(logical_height);
    let phys_h = (clamped_h * scale).round().max(1.0) as u32;

    if apply_pin {
        let _ = bar.set_always_on_top(pinned);
    }

    let current_bounds = match (bar.outer_position(), bar.outer_size()) {
        (Ok(pos), Ok(size)) => Some((pos.x, pos.y, size.width, size.height)),
        _ => None,
    };
    let rect = compute_caption_bar_rect(
        work_area.position.x,
        work_area.position.y,
        work_area.size.width,
        work_area.size.height,
        phys_h,
        pinned,
        visible,
        current_bounds,
    );
    apply_caption_bar_rect_atomic(&bar, rect.x, rect.y, rect.w, rect.h);
    Ok(clamped_h)
}

pub fn exit_caption_bar_inner(app: &AppHandle, state: &AppState) -> Result<(), String> {
    if let Some(bar) = app.get_webview_window("caption-bar") {
        let _ = bar.hide();
    }
    if let Some(main_win) = app.get_webview_window("main") {
        let _ = main_win.show();
        let _ = main_win.set_focus();
    }
    state.is_bar_mode.store(false, Ordering::Release);
    let _ = app.emit(
        "caption-bar:mode",
        CaptionBarModeEventDto { active: false },
    );
    Ok(())
}

#[tauri::command]
pub async fn get_bootstrap_state(
    window: tauri::WebviewWindow,
    state: State<'_, Arc<AppState>>,
) -> Result<BootstrapDto, String> {
    let settings = state.settings_snapshot();
    let devices = state.session.list_devices().await;
    let cable_prompt = state.session.check_cable_prompt().await;
    let secrets = secret_status(&state);
    let resolved_minutes_dir =
        display_resolved_minutes_dir(settings.minutes_folder_path.as_deref());

    let mut initial_notices = if window.label() == "main" {
        state.take_initial_notices()
    } else {
        Vec::new()
    };
    let capture_missing = settings
        .capture_device_id
        .as_deref()
        .is_some_and(|id| !devices.capture.iter().any(|d| d.id == id));
    let render_missing = settings
        .render_device_id
        .as_deref()
        .is_some_and(|id| !devices.render.iter().any(|d| d.id == id));
    if capture_missing || render_missing {
        initial_notices.push(AudioNotices::SAVED_DEVICE_MISSING.to_string());
    }
    if let Some(disclosure) = EngineTransmission::external_disclosure(
        Some(&settings.engine_id),
        Some(&settings.remote_server_url),
    ) {
        initial_notices.push(disclosure.to_string());
    }

    let rows = state.caption_rows_dto();
    let is_running = state.session.is_running();
    let is_viewing_loaded_minutes = state
        .minutes
        .lock()
        .map(|m| m.is_viewing_loaded_minutes())
        .unwrap_or(false);
    let telemetry = state
        .session
        .get_telemetry(&settings.engine_id, &settings.remote_server_url);

    Ok(BootstrapDto {
        settings: settings.to_dto(),
        engines: EngineIds::supported_options(),
        devices,
        secrets,
        resolved_minutes_dir,
        cable_prompt,
        initial_notices,
        rows,
        is_running,
        is_viewing_loaded_minutes,
        transmit_status_text: telemetry.transmit_status_text,
    })
}

#[tauri::command]
pub async fn update_settings(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    patch: SettingsPatchDto,
) -> Result<ActionResultDto, String> {
    let (prev_settings, next_settings) = {
        let mut rt = state
            .settings
            .lock()
            .map_err(|_| "설정 잠금 오류".to_string())?;
        let prev = rt.settings.clone();
        let (next, next_persisted) =
            match apply_settings_patch(&rt.settings, &rt.persisted_engine_id, &patch) {
                Ok(pair) => pair,
                Err(msg) => return Ok(ActionResultDto::err(msg)),
            };
        rt.settings = next.clone();
        rt.persisted_engine_id = next_persisted;
        rt.defer_save = false;
        let _ = state
            .settings_store
            .save(&rt.settings, &rt.persisted_engine_id);
        (prev, next)
    };

    let lang_changed = prev_settings.source_language_hint != next_settings.source_language_hint
        || prev_settings.target_language != next_settings.target_language;
    let devices_changed = prev_settings.capture_device_id != next_settings.capture_device_id
        || prev_settings.render_device_id != next_settings.render_device_id;
    let glossary_changed = prev_settings.glossary_entries != next_settings.glossary_entries
        || prev_settings.glossary_hints != next_settings.glossary_hints;

    if glossary_changed {
        state.refresh_glossary(&next_settings);
    }

    state
        .session
        .update_settings_runtime(next_settings.clone(), lang_changed, devices_changed)
        .await;

    if glossary_changed {
        state.session.update_glossary_runtime(&next_settings).await;
    }

    if prev_settings.caption_bar_height != next_settings.caption_bar_height
        || prev_settings.always_on_top_bar != next_settings.always_on_top_bar
    {
        if state.is_bar_mode.load(Ordering::Acquire) {
            let _ = dock_caption_bar_window(
                &app,
                next_settings.caption_bar_height,
                next_settings.always_on_top_bar,
                true,
            );
        }
    }

    emit_settings_updated(&app, &state);

    let resolved_dir =
        display_resolved_minutes_dir(next_settings.minutes_folder_path.as_deref());
    Ok(ActionResultDto {
        ok: true,
        notice: None,
        settings: Some(next_settings.to_dto()),
        resolved_minutes_dir: Some(resolved_dir),
    })
}

#[tauri::command]
pub async fn set_secret(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    key: String,
    value: String,
) -> Result<ActionResultDto, String> {
    let target_key = match key.trim().to_ascii_lowercase().as_str() {
        "soniox" => {
            let validated = match validate_soniox_key(&value) {
                Ok(v) => v,
                Err(msg) => return Ok(ActionResultDto::err(msg)),
            };
            if state.secrets.set(KEY_SONIOX_API, &validated).is_err() {
                return Ok(ActionResultDto::err(KEY_STORE_FAILED));
            }
            "soniox"
        }
        "cohere" => {
            if value.is_empty() {
                return Ok(ActionResultDto::err(EMPTY_REMOTE_TOKEN));
            }
            if !is_valid_remote_token(&value) {
                return Ok(ActionResultDto::err(INVALID_REMOTE_TOKEN));
            }
            if state.secrets.set(KEY_REMOTE_SERVER_TOKEN, &value).is_err() {
                return Ok(ActionResultDto::err(KEY_STORE_FAILED));
            }
            "cohere"
        }
        _ => return Ok(ActionResultDto::err("알 수 없는 자격 증명 키입니다.")),
    };

    let status = secret_status(&state);
    let _ = app.emit("secrets:updated", status);
    let notice = if target_key == "soniox" {
        "Soniox API 키가 저장되었습니다."
    } else {
        "Cohere 원격 서버 토큰이 저장되었습니다."
    };
    Ok(ActionResultDto::ok_with_notice(notice))
}

#[tauri::command]
pub async fn delete_secret(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    key: String,
) -> Result<ActionResultDto, String> {
    let store_key = match key.trim().to_ascii_lowercase().as_str() {
        "soniox" => KEY_SONIOX_API,
        "cohere" => KEY_REMOTE_SERVER_TOKEN,
        _ => return Ok(ActionResultDto::err("알 수 없는 자격 증명 키입니다.")),
    };

    if state.secrets.delete(store_key).is_err() {
        return Ok(ActionResultDto::err(KEY_STORE_FAILED));
    }

    let status = secret_status(&state);
    let _ = app.emit("secrets:updated", status);
    Ok(ActionResultDto::ok_with_notice("자격 증명이 삭제되었습니다."))
}

#[tauri::command]
pub async fn get_secret_status(state: State<'_, Arc<AppState>>) -> Result<SecretStatusDto, String> {
    Ok(secret_status(&state))
}

#[tauri::command]
pub async fn refresh_audio_devices(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
) -> Result<AudioDevicesDto, String> {
    let devices = state.session.list_devices().await;
    let _ = app.emit("devices:changed", devices.clone());
    Ok(devices)
}

#[tauri::command]
pub async fn respond_audio_routing(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    accept: bool,
) -> Result<ActionResultDto, String> {
    if !accept {
        return Ok(ActionResultDto::ok_quiet());
    }
    match state.session.switch_to_cable().await {
        Ok(()) => {
            let msg = "Windows 기본 출력을 CABLE Input으로 바꿨습니다 — 앱을 끄면 원래대로 되돌립니다.";
            emit_notice(&app, msg);
            Ok(ActionResultDto::ok_with_notice(msg))
        }
        Err(_) => {
            let _ = state.session.restore_pending_output().await;
            let msg = "Windows 오디오 설정을 바꾸지 못했습니다 — 소리 설정에서 직접 바꾸세요.";
            emit_notice(&app, msg);
            Ok(ActionResultDto::err(msg))
        }
    }
}

#[tauri::command]
pub async fn open_vbcable_download(app: AppHandle) -> Result<ActionResultDto, String> {
    match app.opener().open_url(VBCABLE_DOWNLOAD_URL, None::<&str>) {
        Ok(()) => Ok(ActionResultDto::ok_quiet()),
        Err(_) => Ok(ActionResultDto::err(format!(
            "브라우저를 열지 못했습니다 — {VBCABLE_DOWNLOAD_URL} 에서 VB-CABLE을 내려받으세요."
        ))),
    }
}

#[tauri::command]
pub async fn start_session(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
) -> Result<ActionResultDto, String> {
    let settings = state.settings_snapshot();
    if settings.output_mode != OutputMode::SpeakerOnly {
        let sec = secret_status(&state);
        let preflight = EnginePreflight::evaluate(
            &settings.engine_id,
            sec.has_soniox_key,
            Some(&settings.remote_server_url),
            sec.has_remote_token,
        );
        if !preflight.can_start {
            let msg = preflight.notices.join(" / ");
            emit_notice(&app, &msg);
            return Ok(ActionResultDto::err(msg));
        }
    }

    let was_loaded = state
        .minutes
        .lock()
        .map(|m| m.is_viewing_loaded_minutes())
        .unwrap_or(false);
    if was_loaded {
        let rev = state
            .captions
            .lock()
            .map(|mut c| c.clear())
            .unwrap_or(0);
        if let Ok(mut m) = state.minutes.lock() {
            m.exit_loaded_view();
        }
        let _ = app.emit(
            "caption:reset",
            CaptionResetEventDto {
                revision: rev,
                rows: Vec::new(),
                is_viewing_loaded_minutes: false,
            },
        );
    }

    let row_count = state
        .captions
        .lock()
        .map(|c| c.rows().len())
        .unwrap_or(0);
    let session_id = state
        .minutes
        .lock()
        .map(|mut m| m.begin_live_session(row_count))
        .unwrap_or(0);

    let rec_start_notice = match state.session.start(settings.clone()).await {
        Ok(warning) => warning,
        Err(err_msg) => {
            if let Ok(mut m) = state.minutes.lock() {
                m.discard_session(session_id);
            }
            emit_notice(&app, &err_msg);
            return Ok(ActionResultDto::err(err_msg));
        }
    };

    let disclosure = EngineTransmission::external_disclosure(
        Some(&settings.engine_id),
        Some(&settings.remote_server_url),
    )
    .map(str::to_string);
    let combined_notice = match (disclosure, rec_start_notice) {
        (Some(a), Some(b)) => Some(format!("{a} · {b}")),
        (Some(a), None) => Some(a),
        (None, Some(b)) => Some(b),
        (None, None) => None,
    };
    if let Some(n) = &combined_notice {
        emit_notice(&app, n.clone());
    }
    emit_settings_updated(&app, &state);
    Ok(ActionResultDto {
        ok: true,
        notice: combined_notice,
        settings: None,
        resolved_minutes_dir: None,
    })
}

#[tauri::command]
pub async fn stop_session(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
) -> Result<ActionResultDto, String> {
    let rec_notice = state.session.stop().await;

    let finalized = state
        .captions
        .lock()
        .ok()
        .and_then(|mut c| c.finalize_open_rows());
    if let Some((revision, updated_rows)) = finalized {
        let dtos = updated_rows.iter().map(|r| r.to_dto()).collect();
        let _ = app.emit(
            "caption:upsert",
            CaptionUpsertEventDto {
                revision,
                rows: dtos,
            },
        );
    }

    let outcome = state.run_end_live_session_auto_save();
    if outcome.requires_bar_exit && state.is_bar_mode.load(Ordering::Acquire) {
        let _ = exit_caption_bar_inner(&app, &state);
    }
    let combined_notice = match (outcome.notice, rec_notice) {
        (Some(a), Some(b)) => Some(format!("{a} · {b}")),
        (Some(a), None) => Some(a),
        (None, Some(b)) => Some(b),
        (None, None) => None,
    };
    if let Some(notice) = &combined_notice {
        emit_notice(&app, notice.clone());
    }
    emit_settings_updated(&app, &state);

    Ok(ActionResultDto {
        ok: outcome.succeeded,
        notice: combined_notice,
        settings: None,
        resolved_minutes_dir: None,
    })
}

#[tauri::command]
pub async fn set_output_mode(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    mode: OutputMode,
) -> Result<ActionResultDto, String> {
    let settings = {
        let mut rt = state
            .settings
            .lock()
            .map_err(|_| "설정 잠금 오류".to_string())?;
        rt.settings.output_mode = mode;
        rt.defer_save = false;
        let _ = state
            .settings_store
            .save(&rt.settings, &rt.persisted_engine_id);
        rt.settings.clone()
    };

    let mut preflight_notice = None;
    if state.session.is_running() && mode != OutputMode::SpeakerOnly {
        let sec = secret_status(&state);
        let preflight = EnginePreflight::evaluate(
            &settings.engine_id,
            sec.has_soniox_key,
            Some(&settings.remote_server_url),
            sec.has_remote_token,
        );
        if !preflight.notices.is_empty() {
            let msg = preflight.notices.join(" / ");
            emit_notice(&app, &msg);
            preflight_notice = Some(msg);
        }
    }

    state.session.set_mode(mode).await;
    emit_settings_updated(&app, &state);
    Ok(ActionResultDto {
        ok: true,
        notice: preflight_notice,
        settings: Some(settings.to_dto()),
        resolved_minutes_dir: None,
    })
}

#[tauri::command]
pub async fn set_languages(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    source_hint: String,
    target: String,
) -> Result<ActionResultDto, String> {
    let norm_src = match try_normalize_language_hint(Some(&source_hint)) {
        Ok(v) => v,
        Err(msg) => return Ok(ActionResultDto::err(msg)),
    };
    let norm_tgt = match try_normalize_target_language(Some(&target)) {
        Ok(v) => v,
        Err(msg) => return Ok(ActionResultDto::err(msg)),
    };

    let settings = {
        let mut rt = state
            .settings
            .lock()
            .map_err(|_| "설정 잠금 오류".to_string())?;
        rt.settings.source_language_hint = norm_src;
        rt.settings.target_language = norm_tgt;
        rt.defer_save = false;
        let _ = state
            .settings_store
            .save(&rt.settings, &rt.persisted_engine_id);
        rt.settings.clone()
    };

    state
        .session
        .update_settings_runtime(settings.clone(), true, false)
        .await;
    emit_settings_updated(&app, &state);

    Ok(ActionResultDto {
        ok: true,
        notice: None,
        settings: Some(settings.to_dto()),
        resolved_minutes_dir: None,
    })
}

#[tauri::command]
pub async fn pick_minutes_folder(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
) -> Result<Option<String>, String> {
    let initial = resolve_dialog_initial_dir(&state);
    Ok(pick_folder_async(&app, initial)
        .await
        .map(|p| p.to_string_lossy().into_owned()))
}

#[tauri::command]
pub async fn open_meeting_folder(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
) -> Result<ActionResultDto, String> {
    let settings = state.settings_snapshot();
    let resolved = match resolve_minutes_directory(settings.minutes_folder_path.as_deref()) {
        Ok(r) => r,
        Err(e) => return Ok(ActionResultDto::err(e.to_string())),
    };
    let path_str = resolved.path.to_string_lossy().into_owned();
    match app.opener().open_path(&path_str, None::<&str>) {
        Ok(()) => Ok(ActionResultDto {
            ok: true,
            notice: resolved.notice,
            settings: None,
            resolved_minutes_dir: Some(path_str),
        }),
        Err(err) => {
            tracing::warn!(error = %err, "failed to open meeting folder in explorer");
            Ok(ActionResultDto::err(
                "녹음·회의록 저장 폴더를 탐색기에서 열지 못했습니다.",
            ))
        }
    }
}

#[tauri::command]
pub async fn pick_and_check_minutes_save(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
) -> Result<ManualSaveCheckDto, String> {
    let has_content = {
        let captions = state.captions.lock().map_err(|_| "잠금 오류".to_string())?;
        crate::minutes::coordinator::MinutesCoordinator::has_substantive_content(captions.rows())
    };
    if !has_content {
        return Ok(ManualSaveCheckDto {
            has_content: false,
            selected_path: None,
            primary_path: None,
            secondary_path: None,
            existing_paths: Vec::new(),
            notice: Some(EMPTY_SAVE_NOTICE.to_string()),
        });
    }

    let initial = resolve_dialog_initial_dir(&state);
    let default_name = format!("{}.txt", build_default_prefix(Utc::now()));
    let Some(picked) = pick_save_file_async(
        &app,
        "회의록 저장",
        "텍스트 파일",
        "txt",
        &default_name,
        initial,
    )
    .await
    else {
        return Ok(ManualSaveCheckDto {
            has_content: true,
            selected_path: None,
            primary_path: None,
            secondary_path: None,
            existing_paths: Vec::new(),
            notice: None,
        });
    };

    let settings = state.settings_snapshot();
    let rows = state.caption_rows_cloned();
    let check = state
        .minutes
        .lock()
        .map_err(|_| "잠금 오류".to_string())?
        .prepare_manual_save(&picked, &settings, &rows);
    Ok(check)
}

#[tauri::command]
pub async fn confirm_save_minutes(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    selected_path: String,
) -> Result<ActionResultDto, String> {
    let settings = state.settings_snapshot();
    let rows = state.caption_rows_cloned();
    let res = state
        .minutes
        .lock()
        .map_err(|_| "잠금 오류".to_string())?
        .confirm_manual_save(&selected_path, &settings, &rows);
    if let Some(n) = &res.notice {
        emit_notice(&app, n.clone());
    }
    Ok(res)
}

#[tauri::command]
pub async fn pick_and_open_minutes(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
) -> Result<ActionResultDto, String> {
    if state.session.is_busy() {
        return Ok(ActionResultDto::err(OPEN_BLOCKED_WHILE_RUNNING_NOTICE));
    }

    let initial = resolve_dialog_initial_dir(&state);
    let Some(picked) = pick_open_file_async(&app, initial).await else {
        return Ok(ActionResultDto::ok_quiet());
    };

    let _gate = state.session.session_gate().lock().await;
    let busy = state.session.is_busy();
    let (loaded, notice) = {
        let mut minutes = state.minutes.lock().map_err(|_| "잠금 오류".to_string())?;
        match minutes.open_minutes(&picked, busy) {
            Ok(pair) => pair,
            Err(msg) => {
                emit_notice(&app, &msg);
                return Ok(ActionResultDto::err(msg));
            }
        }
    };

    let rev = {
        let mut captions = state.captions.lock().map_err(|_| "잠금 오류".to_string())?;
        captions
            .replace_all_segments(loaded.segments)
            .map_err(|_| "자막 목록 교체 실패".to_string())?
    };
    let rows = state.caption_rows_dto();
    let _ = app.emit(
        "caption:reset",
        CaptionResetEventDto {
            revision: rev,
            rows,
            is_viewing_loaded_minutes: true,
        },
    );
    emit_notice(&app, &notice);
    Ok(ActionResultDto::ok_with_notice(notice))
}

#[tauri::command]
pub async fn pick_and_export_excel(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
) -> Result<ActionResultDto, String> {
    let has_content = {
        let captions = state.captions.lock().map_err(|_| "잠금 오류".to_string())?;
        crate::minutes::coordinator::MinutesCoordinator::has_substantive_content(captions.rows())
    };
    if !has_content {
        return Ok(ActionResultDto::err(EMPTY_EXPORT_NOTICE));
    }

    let initial = resolve_dialog_initial_dir(&state);
    let default_name = format!("{}.xlsx", build_default_prefix(Utc::now()));
    let Some(picked) = pick_save_file_async(
        &app,
        "엑셀로 내보내기",
        "Excel 통합 문서",
        "xlsx",
        &default_name,
        initial,
    )
    .await
    else {
        return Ok(ActionResultDto::ok_quiet());
    };

    let settings = state.settings_snapshot();
    let rows = state.caption_rows_cloned();
    let res = state
        .minutes
        .lock()
        .map_err(|_| "잠금 오류".to_string())?
        .export_excel(&picked, &settings, &rows);
    if let Some(n) = &res.notice {
        emit_notice(&app, n.clone());
    }
    Ok(res)
}

#[tauri::command]
pub async fn enter_caption_bar(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
) -> Result<ActionResultDto, String> {
    let settings = state.settings_snapshot();
    dock_caption_bar_window(&app, settings.caption_bar_height, settings.always_on_top_bar, true)?;

    if let Some(main_win) = app.get_webview_window("main") {
        let _ = main_win.hide();
    }
    if let Some(bar) = app.get_webview_window("caption-bar") {
        let _ = bar.show();
        let _ = bar.set_focus();
    }

    state.is_bar_mode.store(true, Ordering::Release);
    let _ = app.emit("caption-bar:mode", CaptionBarModeEventDto { active: true });
    Ok(ActionResultDto::ok_quiet())
}

#[tauri::command]
pub async fn exit_caption_bar(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
) -> Result<ActionResultDto, String> {
    exit_caption_bar_inner(&app, &state)?;
    Ok(ActionResultDto::ok_quiet())
}

/// 상단 핸들 드래그 중 디스크 저장 없이 창 하단을 고정한 채 높이만 원자적으로 즉시 조절한다.
#[tauri::command]
pub async fn preview_caption_bar_height(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    height: f64,
) -> Result<f64, String> {
    if !state.is_bar_mode.load(Ordering::Acquire) {
        return Ok(clamp_bar_height(height));
    }
    let pinned = state.settings_snapshot().always_on_top_bar;
    dock_caption_bar_window(&app, height, pinned, false)
}

#[tauri::command]
pub async fn set_caption_bar_height(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    height: f64,
) -> Result<ActionResultDto, String> {
    let clamped = clamp_bar_height(height.round());
    let settings = {
        let mut rt = state
            .settings
            .lock()
            .map_err(|_| "설정 잠금 오류".to_string())?;
        rt.settings.caption_bar_height = clamped;
        rt.defer_save = false;
        let _ = state
            .settings_store
            .save(&rt.settings, &rt.persisted_engine_id);
        rt.settings.clone()
    };

    if state.is_bar_mode.load(Ordering::Acquire) {
        let _ = dock_caption_bar_window(&app, clamped, settings.always_on_top_bar, false);
    }
    emit_settings_updated(&app, &state);
    Ok(ActionResultDto {
        ok: true,
        notice: None,
        settings: Some(settings.to_dto()),
        resolved_minutes_dir: None,
    })
}

#[tauri::command]
pub async fn set_caption_bar_pin(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
    pinned: bool,
) -> Result<ActionResultDto, String> {
    let settings = {
        let mut rt = state
            .settings
            .lock()
            .map_err(|_| "설정 잠금 오류".to_string())?;
        rt.settings.always_on_top_bar = pinned;
        rt.defer_save = false;
        let _ = state
            .settings_store
            .save(&rt.settings, &rt.persisted_engine_id);
        rt.settings.clone()
    };

    if let Some(bar) = app.get_webview_window("caption-bar") {
        let _ = bar.set_always_on_top(pinned);
        if pinned && state.is_bar_mode.load(Ordering::Acquire) {
            let _ = dock_caption_bar_window(&app, settings.caption_bar_height, true, false);
        }
    }

    emit_settings_updated(&app, &state);
    Ok(ActionResultDto {
        ok: true,
        notice: None,
        settings: Some(settings.to_dto()),
        resolved_minutes_dir: None,
    })
}

#[tauri::command]
pub async fn sync_caption_bar_bounds(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
) -> Result<ActionResultDto, String> {
    if !state.is_bar_mode.load(Ordering::Acquire) {
        return Ok(ActionResultDto::ok_quiet());
    }
    let Some(bar) = app.get_webview_window("caption-bar") else {
        return Ok(ActionResultDto::err("자막바 창을 찾을 수 없습니다."));
    };
    let inner_size = bar.inner_size().map_err(|e| e.to_string())?;
    let scale = bar.scale_factor().unwrap_or(1.0);
    let logical_h = clamp_bar_height(((inner_size.height as f64) / scale.max(0.1)).round());

    let settings = {
        let mut rt = state
            .settings
            .lock()
            .map_err(|_| "설정 잠금 오류".to_string())?;
        rt.settings.caption_bar_height = logical_h;
        rt.defer_save = false;
        let _ = state
            .settings_store
            .save(&rt.settings, &rt.persisted_engine_id);
        rt.settings.clone()
    };

    let _ = dock_caption_bar_window(&app, logical_h, settings.always_on_top_bar, false);

    emit_settings_updated(&app, &state);
    Ok(ActionResultDto {
        ok: true,
        notice: None,
        settings: Some(settings.to_dto()),
        resolved_minutes_dir: None,
    })
}

#[tauri::command]
pub async fn open_glossary_window(app: AppHandle) -> Result<ActionResultDto, String> {
    let Some(win) = app.get_webview_window("glossary") else {
        return Ok(ActionResultDto::err("용어사전 창을 찾을 수 없습니다."));
    };
    let _ = win.unminimize();
    let _ = win.show();
    let _ = win.set_focus();
    Ok(ActionResultDto::ok_quiet())
}

#[tauri::command]
pub async fn apply_glossary_to_current_captions(
    app: AppHandle,
    state: State<'_, Arc<AppState>>,
) -> Result<ActionResultDto, String> {
    let replacer = state.glossary_replacer();
    if replacer.is_empty() {
        return Ok(ActionResultDto::ok_with_notice(
            "등록된 오인식 교정 규칙이 없습니다.",
        ));
    }

    let outcome = {
        let mut captions = state.captions.lock().map_err(|_| "잠금 오류".to_string())?;
        captions.apply_glossary(&replacer).map(|(revision, changed_rows)| {
            let rows = captions.rows().iter().map(|r| r.to_dto()).collect::<Vec<_>>();
            (revision, changed_rows, rows)
        })
    };

    let Some((revision, changed_rows, rows)) = outcome else {
        return Ok(ActionResultDto::ok_with_notice(
            "현재 자막에서 교정할 항목이 없습니다.",
        ));
    };

    let viewing = state
        .minutes
        .lock()
        .map(|m| m.is_viewing_loaded_minutes())
        .unwrap_or(false);
    let _ = app.emit(
        "caption:reset",
        CaptionResetEventDto {
            revision,
            rows,
            is_viewing_loaded_minutes: viewing,
        },
    );
    let msg = format!("현재 자막 {changed_rows}개 항목을 용어사전으로 교정했습니다.");
    emit_notice(&app, &msg);
    Ok(ActionResultDto::ok_with_notice(msg))
}

#[allow(dead_code)]
fn _path_check(_p: &Path) {}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn compute_caption_bar_rect_handles_pinned_unpinned_top_clamp_and_negative_monitors() {
        // 1) 좌측 보조 모니터(음수 X 좌표), 핀 고정 하단 도킹
        let pinned = compute_caption_bar_rect(-1920, 0, 1920, 1040, 200, true, true, None);
        assert_eq!(
            pinned,
            CaptionBarRect {
                x: -1920,
                y: 840,
                w: 1920,
                h: 200,
            }
        );

        // 2) 핀 해제 상태: 하단 앵커(500 + 132 = 632)를 고정한 채 위로 확장
        let unpinned = compute_caption_bar_rect(
            0,
            0,
            1920,
            1040,
            232,
            false,
            true,
            Some((100, 500, 1200, 132)),
        );
        assert_eq!(
            unpinned,
            CaptionBarRect {
                x: 100,
                y: 400,
                w: 1200,
                h: 232,
            }
        );

        // 3) 핀 해제 상태에서 작업 영역 상단(work_y=0)에 닿으면 하단(300)은 유지하고 높이만 300으로 클램핑
        let clamped_top = compute_caption_bar_rect(
            0,
            0,
            1920,
            1040,
            420,
            false,
            true,
            Some((100, 168, 1200, 132)),
        );
        assert_eq!(
            clamped_top,
            CaptionBarRect {
                x: 100,
                y: 0,
                w: 1200,
                h: 300,
            }
        );
        assert_eq!(clamped_top.y + clamped_top.h as i32, 300);

        // 4) 최초 진입(visible=false) 시 핀 해제여도 작업 영역 하단에 깔끔히 도킹
        let initial = compute_caption_bar_rect(
            0,
            0,
            1920,
            1040,
            132,
            false,
            false,
            Some((0, 0, 1200, 132)),
        );
        assert_eq!(
            initial,
            CaptionBarRect {
                x: 0,
                y: 908,
                w: 1920,
                h: 132,
            }
        );
    }

    #[test]
    fn commands_rs_never_uses_tracing_instrument() {
        let full = include_str!("commands.rs");
        let prod_code = full.split("#[cfg(test)]").next().unwrap_or(full);
        for line in prod_code.lines() {
            let trimmed = line.trim();
            if trimmed.starts_with("//") {
                continue;
            }
            assert!(
                !trimmed.contains("tracing::instrument") && !trimmed.contains("#[instrument"),
                "commands.rs must not use #[tracing::instrument] to prevent secret logging: {trimmed}"
            );
        }
    }
}
