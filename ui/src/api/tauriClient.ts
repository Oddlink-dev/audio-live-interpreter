import { invoke } from "@tauri-apps/api/core";
import { listen, type UnlistenFn } from "@tauri-apps/api/event";
import { getCurrentWindow } from "@tauri-apps/api/window";
import {
  clampCaptionBarFontSize,
  clampCaptionBarHeight,
  clampCaptionFontSize,
  DEFAULT_SETTINGS,
  type ActionResultDto,
  type AudioDevicesDto,
  type BootstrapDto,
  type CaptionBarModeEventDto,
  type CaptionResetEventDto,
  type CaptionUpsertEventDto,
  type ManualSaveCheckDto,
  type OutputMode,
  type SecretKeyType,
  type SecretStatusDto,
  type SessionNoticeEventDto,
  type SettingsDto,
  type SettingsPatchDto,
  type SettingsUpdatedEventDto,
  type TelemetryDto,
} from "../types/ali";

export function isTauriRuntime(): boolean {
  return (
    typeof window !== "undefined" &&
    "__TAURI_INTERNALS__" in window &&
    Boolean((window as unknown as { __TAURI_INTERNALS__?: unknown }).__TAURI_INTERNALS__)
  );
}

let previewSettings: SettingsDto = { ...DEFAULT_SETTINGS };
let northResizeInProgress = false;
let previewSecrets: SecretStatusDto = {
  hasSonioxKey: false,
  hasRemoteToken: false,
};

function buildPreviewBootstrap(): BootstrapDto {
  return {
    settings: { ...previewSettings },
    engines: [
      { id: "cohere", displayName: "Cohere Transcribe 2 Nano (원격 서버 · 번역)" },
      { id: "soniox", displayName: "Soniox (실시간 번역)" },
      { id: "fake", displayName: "가짜 엔진 (데모/테스트)" },
    ],
    devices: {
      capture: [{ id: "default-cap", name: "기본 캡처 장치 (미리보기)", isDefault: true }],
      render: [{ id: "default-ren", name: "기본 스피커 (미리보기)", isDefault: true }],
    },
    secrets: { ...previewSecrets },
    resolvedMinutesDir: ".\\meeting",
    cablePrompt: { kind: "none", cableName: null },
    initialNotices: [
      "브라우저 미리보기 모드입니다 — Tauri 데스크톱 앱에서 오디오/엔진이 연결됩니다.",
    ],
    rows: [],
    isRunning: false,
    isViewingLoadedMinutes: false,
    transmitStatusText: "로컬 · 외부 전송 안 함 (미리보기)",
  };
}

function mergePreviewPatch(patch: SettingsPatchDto): SettingsDto {
  const next: SettingsDto = {
    ...previewSettings,
    ...patch,
  };
  next.captionFontSize = clampCaptionFontSize(next.captionFontSize);
  next.captionBarHeight = clampCaptionBarHeight(next.captionBarHeight);
  next.captionBarFontSize = clampCaptionBarFontSize(next.captionBarFontSize);
  previewSettings = next;
  return { ...previewSettings };
}

export const tauriClient = {
  async getBootstrapState(): Promise<BootstrapDto> {
    if (!isTauriRuntime()) {
      return buildPreviewBootstrap();
    }
    return invoke<BootstrapDto>("get_bootstrap_state");
  },

  async updateSettings(patch: SettingsPatchDto): Promise<ActionResultDto> {
    if (!isTauriRuntime()) {
      const updated = mergePreviewPatch(patch);
      return {
        ok: true,
        notice: null,
        settings: updated,
        resolvedMinutesDir: updated.minutesFolderPath?.trim() || ".\\meeting",
      };
    }
    return invoke<ActionResultDto>("update_settings", { patch });
  },

  async setSecret(key: SecretKeyType, value: string): Promise<ActionResultDto> {
    if (!isTauriRuntime()) {
      if (!value.trim()) {
        return { ok: false, notice: "값을 입력하세요." };
      }
      if (key === "soniox") previewSecrets = { ...previewSecrets, hasSonioxKey: true };
      if (key === "cohere") previewSecrets = { ...previewSecrets, hasRemoteToken: true };
      return { ok: true, notice: "자격 증명을 저장했습니다 (미리보기)." };
    }
    return invoke<ActionResultDto>("set_secret", { key, value });
  },

  async deleteSecret(key: SecretKeyType): Promise<ActionResultDto> {
    if (!isTauriRuntime()) {
      if (key === "soniox") previewSecrets = { ...previewSecrets, hasSonioxKey: false };
      if (key === "cohere") previewSecrets = { ...previewSecrets, hasRemoteToken: false };
      return { ok: true, notice: "자격 증명을 삭제했습니다 (미리보기)." };
    }
    return invoke<ActionResultDto>("delete_secret", { key });
  },

  async getSecretStatus(): Promise<SecretStatusDto> {
    if (!isTauriRuntime()) {
      return { ...previewSecrets };
    }
    return invoke<SecretStatusDto>("get_secret_status");
  },

  async refreshAudioDevices(): Promise<AudioDevicesDto> {
    if (!isTauriRuntime()) {
      return buildPreviewBootstrap().devices;
    }
    return invoke<AudioDevicesDto>("refresh_audio_devices");
  },

  async respondAudioRouting(accept: boolean): Promise<ActionResultDto> {
    if (!isTauriRuntime()) {
      return {
        ok: true,
        notice: accept ? "오디오 라우팅 전환 요청됨 (미리보기)." : null,
      };
    }
    return invoke<ActionResultDto>("respond_audio_routing", { accept });
  },

  async openVbcableDownload(): Promise<ActionResultDto> {
    if (!isTauriRuntime()) {
      window.open("https://vb-audio.com/Cable/", "_blank", "noopener,noreferrer");
      return { ok: true, notice: null };
    }
    return invoke<ActionResultDto>("open_vbcable_download");
  },

  async startSession(): Promise<ActionResultDto> {
    if (!isTauriRuntime()) {
      return { ok: false, notice: "브라우저 미리보기에서는 오디오 통역을 시작할 수 없습니다." };
    }
    return invoke<ActionResultDto>("start_session");
  },

  async stopSession(): Promise<ActionResultDto> {
    if (!isTauriRuntime()) {
      return { ok: true, notice: null };
    }
    return invoke<ActionResultDto>("stop_session");
  },

  async setOutputMode(mode: OutputMode): Promise<ActionResultDto> {
    if (!isTauriRuntime()) {
      const updated = mergePreviewPatch({ outputMode: mode });
      return { ok: true, notice: null, settings: updated };
    }
    return invoke<ActionResultDto>("set_output_mode", { mode });
  },

  async setLanguages(sourceHint: string, target: string): Promise<ActionResultDto> {
    if (!isTauriRuntime()) {
      const updated = mergePreviewPatch({
        sourceLanguageHint: sourceHint,
        targetLanguage: target,
      });
      return { ok: true, notice: null, settings: updated };
    }
    return invoke<ActionResultDto>("set_languages", { sourceHint, target });
  },

  async pickMinutesFolder(): Promise<string | null> {
    if (!isTauriRuntime()) {
      return null;
    }
    return invoke<string | null>("pick_minutes_folder");
  },

  async openMeetingFolder(): Promise<ActionResultDto> {
    if (!isTauriRuntime()) {
      return { ok: false, notice: "브라우저 미리보기에서는 탐색기를 열 수 없습니다." };
    }
    return invoke<ActionResultDto>("open_meeting_folder");
  },

  async pickAndCheckMinutesSave(): Promise<ManualSaveCheckDto> {
    if (!isTauriRuntime()) {
      return {
        hasContent: false,
        selectedPath: null,
        primaryPath: null,
        secondaryPath: null,
        existingPaths: [],
        notice: "브라우저 미리보기에서는 파일 저장을 지원하지 않습니다.",
      };
    }
    return invoke<ManualSaveCheckDto>("pick_and_check_minutes_save");
  },

  async confirmSaveMinutes(selectedPath: string): Promise<ActionResultDto> {
    if (!isTauriRuntime()) {
      return { ok: false, notice: "브라우저 미리보기에서는 파일 저장을 지원하지 않습니다." };
    }
    return invoke<ActionResultDto>("confirm_save_minutes", { selectedPath });
  },

  async pickAndOpenMinutes(): Promise<ActionResultDto> {
    if (!isTauriRuntime()) {
      return { ok: false, notice: "브라우저 미리보기에서는 파일 열기를 지원하지 않습니다." };
    }
    return invoke<ActionResultDto>("pick_and_open_minutes");
  },

  async pickAndExportExcel(): Promise<ActionResultDto> {
    if (!isTauriRuntime()) {
      return { ok: false, notice: "브라우저 미리보기에서는 엑셀 내보내기를 지원하지 않습니다." };
    }
    return invoke<ActionResultDto>("pick_and_export_excel");
  },

  async enterCaptionBar(): Promise<ActionResultDto> {
    if (!isTauriRuntime()) {
      const url = new URL(window.location.href);
      url.searchParams.set("view", "bar");
      window.history.replaceState(null, "", url.toString());
      window.dispatchEvent(new PopStateEvent("popstate"));
      return { ok: true, notice: null };
    }
    return invoke<ActionResultDto>("enter_caption_bar");
  },

  async exitCaptionBar(): Promise<ActionResultDto> {
    if (!isTauriRuntime()) {
      const url = new URL(window.location.href);
      url.searchParams.delete("view");
      window.history.replaceState(null, "", url.toString());
      window.dispatchEvent(new PopStateEvent("popstate"));
      return { ok: true, notice: null };
    }
    return invoke<ActionResultDto>("exit_caption_bar");
  },

  setNorthResizeInProgress(active: boolean): void {
    northResizeInProgress = active;
  },

  isNorthResizeInProgress(): boolean {
    return northResizeInProgress;
  },

  async previewCaptionBarHeight(height: number): Promise<number> {
    const clamped = clampCaptionBarHeight(height);
    if (!isTauriRuntime()) {
      mergePreviewPatch({ captionBarHeight: clamped });
      return clamped;
    }
    try {
      return await invoke<number>("preview_caption_bar_height", { height: clamped });
    } catch {
      return clamped;
    }
  },

  async setCaptionBarHeight(height: number): Promise<ActionResultDto> {
    const clamped = clampCaptionBarHeight(height);
    if (!isTauriRuntime()) {
      const updated = mergePreviewPatch({ captionBarHeight: clamped });
      return { ok: true, notice: null, settings: updated };
    }
    return invoke<ActionResultDto>("set_caption_bar_height", { height: clamped });
  },

  async setCaptionBarPin(pinned: boolean): Promise<ActionResultDto> {
    if (!isTauriRuntime()) {
      const updated = mergePreviewPatch({ alwaysOnTopBar: pinned });
      return { ok: true, notice: null, settings: updated };
    }
    return invoke<ActionResultDto>("set_caption_bar_pin", { pinned });
  },

  async openGlossaryWindow(): Promise<ActionResultDto> {
    if (!isTauriRuntime()) {
      const url = new URL(window.location.href);
      url.searchParams.set("view", "glossary");
      window.history.replaceState(null, "", url.toString());
      window.dispatchEvent(new PopStateEvent("popstate"));
      return { ok: true, notice: null };
    }
    return invoke<ActionResultDto>("open_glossary_window");
  },

  async applyGlossaryToCurrentCaptions(): Promise<ActionResultDto> {
    if (!isTauriRuntime()) {
      return { ok: true, notice: "브라우저 미리보기 모드입니다." };
    }
    return invoke<ActionResultDto>("apply_glossary_to_current_captions");
  },

  async syncCaptionBarBounds(): Promise<ActionResultDto> {
    if (!isTauriRuntime()) {
      return { ok: true, notice: null, settings: { ...previewSettings } };
    }
    return invoke<ActionResultDto>("sync_caption_bar_bounds");
  },

  async startNorthResize(): Promise<void> {
    if (!isTauriRuntime()) return;
    try {
      await getCurrentWindow().startResizeDragging("North");
    } catch {
      // Ignore if resize dragging is unavailable in non-resizable test contexts.
    }
  },

  async toggleFullscreen(): Promise<boolean> {
    if (!isTauriRuntime()) {
      if (!document.fullscreenElement) {
        await document.documentElement.requestFullscreen?.().catch(() => undefined);
        return true;
      }
      await document.exitFullscreen?.().catch(() => undefined);
      return false;
    }
    const win = getCurrentWindow();
    const current = await win.isFullscreen();
    await win.setFullscreen(!current);
    return !current;
  },

  getWindowMode(): "main" | "caption-bar" | "glossary" {
    if (typeof window !== "undefined") {
      const params = new URLSearchParams(window.location.search);
      const view = params.get("view");
      if (view === "bar") {
        return "caption-bar";
      }
      if (view === "glossary") {
        return "glossary";
      }
    }
    if (isTauriRuntime()) {
      try {
        const label = getCurrentWindow().label;
        if (label === "caption-bar") {
          return "caption-bar";
        }
        if (label === "glossary") {
          return "glossary";
        }
      } catch {
        // Fallback to URL param detection.
      }
    }
    return "main";
  },
};

export interface AliEventHandlers {
  onCaptionUpsert?: (payload: CaptionUpsertEventDto) => void;
  onCaptionReset?: (payload: CaptionResetEventDto) => void;
  onTelemetry?: (payload: TelemetryDto) => void;
  onNotice?: (payload: SessionNoticeEventDto) => void;
  onDevicesChanged?: (payload: AudioDevicesDto) => void;
  onSettingsUpdated?: (payload: SettingsUpdatedEventDto) => void;
  onSecretsUpdated?: (payload: SecretStatusDto) => void;
  onCaptionBarMode?: (payload: CaptionBarModeEventDto) => void;
}

export async function subscribeAliEvents(
  handlers: AliEventHandlers,
): Promise<() => void> {
  if (!isTauriRuntime()) {
    return () => undefined;
  }

  const unlisteners: UnlistenFn[] = [];
  const register = async <T>(
    event: string,
    handler?: (payload: T) => void,
  ): Promise<void> => {
    if (!handler) return;
    const unlisten = await listen<T>(event, (e) => handler(e.payload));
    unlisteners.push(unlisten);
  };

  await Promise.all([
    register<CaptionUpsertEventDto>("caption:upsert", handlers.onCaptionUpsert),
    register<CaptionResetEventDto>("caption:reset", handlers.onCaptionReset),
    register<TelemetryDto>("session:telemetry", handlers.onTelemetry),
    register<SessionNoticeEventDto>("session:notice", handlers.onNotice),
    register<AudioDevicesDto>("devices:changed", handlers.onDevicesChanged),
    register<SettingsUpdatedEventDto>("settings:updated", handlers.onSettingsUpdated),
    register<SecretStatusDto>("secrets:updated", handlers.onSecretsUpdated),
    register<CaptionBarModeEventDto>("caption-bar:mode", handlers.onCaptionBarMode),
  ]);

  return () => {
    for (const unlisten of unlisteners) {
      try {
        unlisten();
      } catch {
        // Ignore unlisten errors on teardown.
      }
    }
  };
}
