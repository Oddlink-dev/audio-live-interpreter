import { useCallback, useEffect, useState } from "react";
import {
  Eye,
  EyeOff,
  FolderOpen,
  FolderSearch,
  KeyRound,
  RefreshCw,
  RotateCcw,
  ShieldAlert,
  Trash2,
  X,
} from "lucide-react";
import { tauriClient } from "../api/tauriClient";
import {
  CAPTION_BAR_FONT_MAX,
  CAPTION_BAR_FONT_MIN,
  CAPTION_BAR_FONT_STEP,
  CAPTION_BAR_HEIGHT_MAX,
  CAPTION_BAR_HEIGHT_MIN,
  CAPTION_FONT_MAX,
  CAPTION_FONT_MIN,
  CAPTION_FONT_STEP,
  SOURCE_LANGUAGE_OPTIONS,
  TARGET_LANGUAGE_OPTIONS,
  type AudioDevicesDto,
  type SecretKeyType,
  type SecretStatusDto,
  type SettingsDto,
  type SettingsPatchDto,
} from "../types/ali";

export interface SettingsModalProps {
  isOpen: boolean;
  settings: SettingsDto;
  devices: AudioDevicesDto;
  secrets: SecretStatusDto;
  resolvedMinutesDir: string;
  onClose: () => void;
  onDevicesRefreshed: (devices: AudioDevicesDto) => void;
  onSecretsUpdated: (secrets: SecretStatusDto) => void;
  onSettingsApplied: (settings: SettingsDto, resolvedMinutesDir?: string) => void;
  onShowNotice: (message: string) => void;
}

export function SettingsModal({
  isOpen,
  settings,
  devices,
  secrets,
  resolvedMinutesDir,
  onClose,
  onDevicesRefreshed,
  onSecretsUpdated,
  onSettingsApplied,
  onShowNotice,
}: SettingsModalProps) {
  const [draft, setDraft] = useState<SettingsDto>(settings);
  const [sonioxKeyInput, setSonioxKeyInput] = useState("");
  const [remoteTokenInput, setRemoteTokenInput] = useState("");
  const [showSonioxKey, setShowSonioxKey] = useState(false);
  const [showRemoteToken, setShowRemoteToken] = useState(false);
  const [secretFeedback, setSecretFeedback] = useState<string | null>(null);
  const [errorMessage, setErrorMessage] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const [refreshingDevices, setRefreshingDevices] = useState(false);

  // Sync draft when opening and strictly wipe secret inputs whenever closed.
  useEffect(() => {
    if (isOpen) {
      setDraft(settings);
      setErrorMessage(null);
      setSecretFeedback(null);
    } else {
      setSonioxKeyInput("");
      setRemoteTokenInput("");
      setShowSonioxKey(false);
      setShowRemoteToken(false);
      setErrorMessage(null);
      setSecretFeedback(null);
    }
  }, [isOpen, settings]);

  const handleClose = useCallback(() => {
    // Wipe in-memory secret input state immediately on close.
    setSonioxKeyInput("");
    setRemoteTokenInput("");
    setShowSonioxKey(false);
    setShowRemoteToken(false);
    onClose();
  }, [onClose]);

  useEffect(() => {
    if (!isOpen) return;
    const handleKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        e.stopPropagation();
        handleClose();
      }
    };
    window.addEventListener("keydown", handleKey);
    return () => window.removeEventListener("keydown", handleKey);
  }, [handleClose, isOpen]);

  if (!isOpen) return null;

  const handleRefreshDevices = async () => {
    setRefreshingDevices(true);
    try {
      const nextDevices = await tauriClient.refreshAudioDevices();
      onDevicesRefreshed(nextDevices);
    } finally {
      setRefreshingDevices(false);
    }
  };

  const handleSaveSecret = async (key: SecretKeyType) => {
    const raw = key === "soniox" ? sonioxKeyInput : remoteTokenInput;
    const result = await tauriClient.setSecret(key, raw);
    if (!result.ok) {
      setErrorMessage(result.notice ?? "시크릿 저장에 실패했습니다.");
      return;
    }
    setErrorMessage(null);
    setSecretFeedback(
      result.notice ??
        (key === "soniox"
          ? "Soniox API 키를 저장했습니다."
          : "Cohere 접속 토큰을 저장했습니다."),
    );
    if (key === "soniox") {
      setSonioxKeyInput("");
      setShowSonioxKey(false);
    } else {
      setRemoteTokenInput("");
      setShowRemoteToken(false);
    }
    const nextSecrets = await tauriClient.getSecretStatus();
    onSecretsUpdated(nextSecrets);
  };

  const handleDeleteSecret = async (key: SecretKeyType) => {
    const result = await tauriClient.deleteSecret(key);
    if (!result.ok) {
      setErrorMessage(result.notice ?? "시크릿 삭제에 실패했습니다.");
      return;
    }
    setErrorMessage(null);
    setSecretFeedback(
      result.notice ??
        (key === "soniox"
          ? "Soniox API 키를 삭제했습니다."
          : "Cohere 접속 토큰을 삭제했습니다."),
    );
    if (key === "soniox") {
      setSonioxKeyInput("");
      setShowSonioxKey(false);
    } else {
      setRemoteTokenInput("");
      setShowRemoteToken(false);
    }
    const nextSecrets = await tauriClient.getSecretStatus();
    onSecretsUpdated(nextSecrets);
  };

  const handleBrowseMinutesFolder = async () => {
    const picked = await tauriClient.pickMinutesFolder();
    if (picked !== null) {
      setDraft((prev) => ({ ...prev, minutesFolderPath: picked }));
    }
  };

  const handleRestoreDefaultFolder = () => {
    setDraft((prev) => ({ ...prev, minutesFolderPath: null }));
  };

  const handleOpenFolder = async () => {
    const result = await tauriClient.openMeetingFolder();
    if (result.notice) {
      if (result.ok) {
        onShowNotice(result.notice);
      } else {
        setErrorMessage(result.notice);
      }
    }
  };

  const handleSubmit = async () => {
    setSaving(true);
    setErrorMessage(null);
    try {
      const normalizedFolder =
        draft.minutesFolderPath && draft.minutesFolderPath.trim().length > 0
          ? draft.minutesFolderPath.trim()
          : null;

      const patch: SettingsPatchDto = {
        captureDeviceId: draft.captureDeviceId,
        renderDeviceId: draft.renderDeviceId,
        captionFontSize: draft.captionFontSize,
        captionBarHeight: draft.captionBarHeight,
        captionBarFontSize: draft.captionBarFontSize,
        alwaysOnTopBar: draft.alwaysOnTopBar,
        sourceLanguageHint: draft.sourceLanguageHint,
        targetLanguage: draft.targetLanguage,
        sonioxModel: draft.sonioxModel.trim(),
        minutesFolderPath: normalizedFolder,
        autoRecord: draft.autoRecord,
        remoteServerUrl: draft.remoteServerUrl.trim(),
      };

      const result = await tauriClient.updateSettings(patch);
      if (!result.ok) {
        setErrorMessage(result.notice ?? "설정을 저장할 수 없습니다.");
        return;
      }

      const appliedSettings = result.settings ?? {
        ...draft,
        minutesFolderPath: normalizedFolder,
      };
      onSettingsApplied(appliedSettings, result.resolvedMinutesDir);
      if (result.notice) {
        onShowNotice(result.notice);
      }
      handleClose();
    } finally {
      setSaving(false);
    }
  };

  return (
    <div
      role="dialog"
      aria-modal="true"
      aria-label="설정"
      className="fixed inset-0 z-50 flex items-center justify-center bg-black/70 p-4 backdrop-blur-[2px]"
    >
      <div className="flex max-h-[88vh] w-full max-w-2xl flex-col overflow-hidden rounded-2xl border border-slate-400/20 bg-[#111827] text-slate-100 shadow-2xl">
        <div className="flex shrink-0 items-center justify-between border-b border-slate-400/15 px-6 py-4">
          <div>
            <h2 className="m-0 text-base font-semibold text-slate-100">
              환경 설정
            </h2>
            <p className="mt-0.5 mb-0 text-xs text-slate-400">
              오디오 장치, 번역 엔진 인증, 자막바 크기 및 회의록 저장 위치를 관리합니다.
            </p>
          </div>
          <button
            type="button"
            aria-label="설정 닫기"
            onClick={handleClose}
            className="rounded-lg p-1.5 text-slate-400 hover:bg-slate-800 hover:text-white cursor-pointer"
          >
            <X className="h-4 w-4" />
          </button>
        </div>

        <div className="ali-scroll min-h-0 flex-1 space-y-5 overflow-y-auto px-6 py-5">
          {/* Audio Devices */}
          <section className="rounded-xl border border-slate-400/15 bg-[#161F30]/60 p-4">
            <div className="mb-3 flex items-center justify-between">
              <h3 className="m-0 text-sm font-semibold text-slate-100">
                오디오 장치
              </h3>
              <button
                type="button"
                onClick={() => void handleRefreshDevices()}
                disabled={refreshingDevices}
                className="inline-flex items-center gap-1.5 rounded-lg border border-slate-400/15 bg-[#0F1624] px-2.5 py-1 text-xs font-medium text-slate-200 hover:bg-slate-800 disabled:opacity-50 cursor-pointer"
              >
                <RefreshCw
                  className={`h-3.5 w-3.5 ${refreshingDevices ? "animate-spin" : ""}`}
                />
                <span>새로고침</span>
              </button>
            </div>

            <div className="grid gap-3 sm:grid-cols-2">
              <div>
                <label
                  htmlFor="settings-capture-device"
                  className="mb-1 block text-xs font-medium text-slate-300"
                >
                  캡처 장치 (입력)
                </label>
                <select
                  id="settings-capture-device"
                  value={draft.captureDeviceId ?? ""}
                  onChange={(e) =>
                    setDraft((prev) => ({
                      ...prev,
                      captureDeviceId: e.target.value || null,
                    }))
                  }
                  className="w-full rounded-lg border border-slate-400/20 bg-[#090D16] px-3 py-2 text-xs text-slate-100 outline-none focus:border-cyan-400/60"
                >
                  <option value="">(시스템 기본)</option>
                  {devices.capture.map((d) => (
                    <option key={d.id} value={d.id}>
                      {d.name}
                      {d.isDefault ? " (기본)" : ""}
                    </option>
                  ))}
                </select>
              </div>

              <div>
                <label
                  htmlFor="settings-render-device"
                  className="mb-1 block text-xs font-medium text-slate-300"
                >
                  재생 장치 (출력)
                </label>
                <select
                  id="settings-render-device"
                  value={draft.renderDeviceId ?? ""}
                  onChange={(e) =>
                    setDraft((prev) => ({
                      ...prev,
                      renderDeviceId: e.target.value || null,
                    }))
                  }
                  className="w-full rounded-lg border border-slate-400/20 bg-[#090D16] px-3 py-2 text-xs text-slate-100 outline-none focus:border-cyan-400/60"
                >
                  <option value="">(시스템 기본)</option>
                  {devices.render.map((d) => (
                    <option key={d.id} value={d.id}>
                      {d.name}
                      {d.isDefault ? " (기본)" : ""}
                    </option>
                  ))}
                </select>
              </div>
            </div>
            <p className="mt-2 mb-0 text-[11px] text-slate-400">
              실행 중 장치를 변경하면 즉시 재연결됩니다. 스피커 출력 사용 시 Teams 입력 장치와 루프가 발생하지 않도록 확인하세요.
            </p>
          </section>

          {/* Engine Settings: Cohere & Soniox */}
          <section className="space-y-4 rounded-xl border border-slate-400/15 bg-[#161F30]/60 p-4">
            <h3 className="m-0 text-sm font-semibold text-slate-100">
              엔진별 설정 및 자격 증명
            </h3>

            {/* Cohere */}
            <div className="space-y-2.5 rounded-lg border border-slate-400/10 bg-[#090D16]/70 p-3.5">
              <div className="flex items-center justify-between">
                <span className="text-xs font-semibold text-cyan-300">
                  Cohere 원격 서버
                </span>
                <span
                  className={`rounded-full px-2 py-0.5 text-[11px] font-medium ${
                    secrets.hasRemoteToken
                      ? "bg-emerald-500/15 text-emerald-300"
                      : "bg-slate-700/60 text-slate-400"
                  }`}
                >
                  {secrets.hasRemoteToken ? "토큰 저장됨" : "토큰 미설정"}
                </span>
              </div>

              <div>
                <label
                  htmlFor="settings-remote-url"
                  className="mb-1 block text-xs text-slate-300"
                >
                  WebSocket 서버 URL
                </label>
                <input
                  id="settings-remote-url"
                  type="text"
                  value={draft.remoteServerUrl}
                  onChange={(e) =>
                    setDraft((prev) => ({
                      ...prev,
                      remoteServerUrl: e.target.value,
                    }))
                  }
                  placeholder="ws://100.92.119.24:8790/ws/transcribe"
                  className="w-full rounded-lg border border-slate-400/20 bg-[#111827] px-3 py-1.5 text-xs text-slate-100 outline-none focus:border-cyan-400/60"
                />
                <p className="mt-1 mb-0 text-[11px] text-slate-400">
                  외부 도메인은 <code className="text-slate-300">wss://</code> 필수, 사설(Tailscale/localhost)은 <code className="text-slate-300">ws://</code> 허용
                </p>
              </div>

              <div>
                <label
                  htmlFor="settings-cohere-token"
                  className="mb-1 block text-xs text-slate-300"
                >
                  접속 토큰 (Windows 자격 증명 관리자 저장)
                </label>
                <div className="flex flex-wrap items-center gap-1.5">
                  <div className="relative min-w-[180px] flex-1">
                    <input
                      id="settings-cohere-token"
                      type={showRemoteToken ? "text" : "password"}
                      value={remoteTokenInput}
                      onChange={(e) => setRemoteTokenInput(e.target.value)}
                      autoComplete="off"
                      placeholder={
                        secrets.hasRemoteToken
                          ? "새 토큰 입력 시 기존 토큰 덮어씀"
                          : "Bearer 접두사 없이 토큰 입력"
                      }
                      className="w-full rounded-lg border border-slate-400/20 bg-[#111827] py-1.5 pr-9 pl-3 text-xs text-slate-100 outline-none focus:border-cyan-400/60"
                    />
                    <button
                      type="button"
                      aria-label={showRemoteToken ? "토큰 숨기기" : "토큰 보기"}
                      onClick={() => setShowRemoteToken((v) => !v)}
                      className="absolute top-1/2 right-2 -translate-y-1/2 text-slate-400 hover:text-slate-200 cursor-pointer"
                    >
                      {showRemoteToken ? (
                        <EyeOff className="h-3.5 w-3.5" />
                      ) : (
                        <Eye className="h-3.5 w-3.5" />
                      )}
                    </button>
                  </div>
                  <button
                    type="button"
                    onClick={() => void handleSaveSecret("cohere")}
                    className="inline-flex items-center gap-1 rounded-lg bg-cyan-500/20 px-2.5 py-1.5 text-xs font-medium text-cyan-200 hover:bg-cyan-500/30 cursor-pointer"
                  >
                    <KeyRound className="h-3.5 w-3.5" />
                    <span>저장</span>
                  </button>
                  <button
                    type="button"
                    onClick={() => void handleDeleteSecret("cohere")}
                    className="inline-flex items-center gap-1 rounded-lg border border-rose-500/30 bg-rose-500/10 px-2.5 py-1.5 text-xs font-medium text-rose-200 hover:bg-rose-500/20 cursor-pointer"
                  >
                    <Trash2 className="h-3.5 w-3.5" />
                    <span>삭제</span>
                  </button>
                </div>
              </div>
            </div>

            {/* Soniox */}
            <div className="space-y-2.5 rounded-lg border border-slate-400/10 bg-[#090D16]/70 p-3.5">
              <div className="flex items-center justify-between">
                <span className="text-xs font-semibold text-amber-300">
                  Soniox 실시간 번역 (외부 서비스)
                </span>
                <span
                  className={`rounded-full px-2 py-0.5 text-[11px] font-medium ${
                    secrets.hasSonioxKey
                      ? "bg-emerald-500/15 text-emerald-300"
                      : "bg-slate-700/60 text-slate-400"
                  }`}
                >
                  {secrets.hasSonioxKey ? "API 키 저장됨" : "API 키 미설정"}
                </span>
              </div>

              <div className="flex items-start gap-2 rounded-lg border border-amber-500/25 bg-amber-500/10 px-3 py-2 text-[11px] text-amber-200">
                <ShieldAlert className="mt-0.5 h-3.5 w-3.5 shrink-0" />
                <span>
                  Soniox 선택 시 회의 오디오가 외부 Soniox 클라우드 서버로 실시간 전송됩니다.
                </span>
              </div>

              <div>
                <label
                  htmlFor="settings-soniox-model"
                  className="mb-1 block text-xs text-slate-300"
                >
                  모델명
                </label>
                <input
                  id="settings-soniox-model"
                  type="text"
                  value={draft.sonioxModel}
                  onChange={(e) =>
                    setDraft((prev) => ({ ...prev, sonioxModel: e.target.value }))
                  }
                  placeholder="stt-rt-v6"
                  className="w-full rounded-lg border border-slate-400/20 bg-[#111827] px-3 py-1.5 text-xs text-slate-100 outline-none focus:border-cyan-400/60"
                />
              </div>

              <div>
                <label
                  htmlFor="settings-soniox-key"
                  className="mb-1 block text-xs text-slate-300"
                >
                  API 키 (저장 후 다시 표시되지 않음)
                </label>
                <div className="flex flex-wrap items-center gap-1.5">
                  <div className="relative min-w-[180px] flex-1">
                    <input
                      id="settings-soniox-key"
                      type={showSonioxKey ? "text" : "password"}
                      value={sonioxKeyInput}
                      onChange={(e) => setSonioxKeyInput(e.target.value)}
                      autoComplete="off"
                      placeholder={
                        secrets.hasSonioxKey
                          ? "새 API 키 입력 시 기존 키 덮어씀"
                          : "Soniox API 키 입력"
                      }
                      className="w-full rounded-lg border border-slate-400/20 bg-[#111827] py-1.5 pr-9 pl-3 text-xs text-slate-100 outline-none focus:border-cyan-400/60"
                    />
                    <button
                      type="button"
                      aria-label={showSonioxKey ? "API 키 숨기기" : "API 키 보기"}
                      onClick={() => setShowSonioxKey((v) => !v)}
                      className="absolute top-1/2 right-2 -translate-y-1/2 text-slate-400 hover:text-slate-200 cursor-pointer"
                    >
                      {showSonioxKey ? (
                        <EyeOff className="h-3.5 w-3.5" />
                      ) : (
                        <Eye className="h-3.5 w-3.5" />
                      )}
                    </button>
                  </div>
                  <button
                    type="button"
                    onClick={() => void handleSaveSecret("soniox")}
                    className="inline-flex items-center gap-1 rounded-lg bg-cyan-500/20 px-2.5 py-1.5 text-xs font-medium text-cyan-200 hover:bg-cyan-500/30 cursor-pointer"
                  >
                    <KeyRound className="h-3.5 w-3.5" />
                    <span>저장</span>
                  </button>
                  <button
                    type="button"
                    onClick={() => void handleDeleteSecret("soniox")}
                    className="inline-flex items-center gap-1 rounded-lg border border-rose-500/30 bg-rose-500/10 px-2.5 py-1.5 text-xs font-medium text-rose-200 hover:bg-rose-500/20 cursor-pointer"
                  >
                    <Trash2 className="h-3.5 w-3.5" />
                    <span>삭제</span>
                  </button>
                </div>
              </div>
            </div>

            {secretFeedback && (
              <p className="m-0 text-xs text-emerald-300">{secretFeedback}</p>
            )}
          </section>

          {/* Minutes folder */}
          <section className="space-y-2.5 rounded-xl border border-slate-400/15 bg-[#161F30]/60 p-4">
            <h3 className="m-0 text-sm font-semibold text-slate-100">
              회의록 저장 폴더
            </h3>
            <p className="m-0 text-xs text-slate-400">
              폴더를 비워두면 실행 폴더 아래{" "}
              <code className="rounded bg-slate-800 px-1 py-0.5 text-cyan-300">
                &lt;exe폴더&gt;\meeting
              </code>{" "}
              폴더를 자동으로 생성해 저장합니다.
            </p>
            <div className="flex flex-wrap items-center gap-1.5">
              <input
                aria-label="회의록 저장 폴더 경로"
                type="text"
                value={draft.minutesFolderPath ?? ""}
                onChange={(e) =>
                  setDraft((prev) => ({
                    ...prev,
                    minutesFolderPath: e.target.value,
                  }))
                }
                placeholder="비워두면 기본 <exe폴더>\meeting 사용"
                className="min-w-[200px] flex-1 rounded-lg border border-slate-400/20 bg-[#090D16] px-3 py-1.5 text-xs text-slate-100 outline-none focus:border-cyan-400/60"
              />
              <button
                type="button"
                onClick={() => void handleBrowseMinutesFolder()}
                className="inline-flex items-center gap-1 rounded-lg border border-slate-400/20 bg-[#0F1624] px-2.5 py-1.5 text-xs font-medium text-slate-200 hover:bg-slate-800 cursor-pointer"
              >
                <FolderSearch className="h-3.5 w-3.5" />
                <span>폴더 선택</span>
              </button>
              <button
                type="button"
                onClick={handleRestoreDefaultFolder}
                className="inline-flex items-center gap-1 rounded-lg border border-slate-400/20 bg-[#0F1624] px-2.5 py-1.5 text-xs font-medium text-slate-200 hover:bg-slate-800 cursor-pointer"
              >
                <RotateCcw className="h-3.5 w-3.5" />
                <span>기본값 복원</span>
              </button>
              <button
                type="button"
                onClick={() => void handleOpenFolder()}
                className="inline-flex items-center gap-1 rounded-lg border border-slate-400/20 bg-[#0F1624] px-2.5 py-1.5 text-xs font-medium text-slate-200 hover:bg-slate-800 cursor-pointer"
              >
                <FolderOpen className="h-3.5 w-3.5 text-amber-300" />
                <span>폴더 열기</span>
              </button>
            </div>
            <div className="rounded-lg bg-[#090D16]/70 px-3 py-1.5 text-[11px] text-slate-300">
              <span className="text-slate-400">현재 실사용 경로: </span>
              <span className="font-mono break-all text-emerald-300">
                {resolvedMinutesDir}
              </span>
            </div>
            <div className="flex items-center justify-between gap-3 rounded-lg border border-slate-400/10 bg-[#090D16]/70 px-3 py-2">
              <div className="min-w-0">
                <label
                  htmlFor="settings-auto-record"
                  className="block text-xs font-medium text-slate-200 cursor-pointer"
                >
                  통역 시작 시 자동 녹음 (MP3)
                </label>
                <p className="mt-0.5 mb-0 text-[11px] text-slate-400">
                  통역 중지 시 같은 폴더에 MP3 파일로 저장됩니다.
                </p>
              </div>
              <input
                id="settings-auto-record"
                type="checkbox"
                checked={draft.autoRecord}
                onChange={(e) =>
                  setDraft((prev) => ({
                    ...prev,
                    autoRecord: e.target.checked,
                  }))
                }
                className="h-4 w-4 shrink-0 accent-cyan-400 cursor-pointer"
              />
            </div>
          </section>

          {/* Caption & Bar display */}
          <section className="space-y-3 rounded-xl border border-slate-400/15 bg-[#161F30]/60 p-4">
            <h3 className="m-0 text-sm font-semibold text-slate-100">
              자막 및 자막바 설정
            </h3>

            <div className="space-y-3">
              <div className="flex items-center justify-between gap-4">
                <label
                  htmlFor="settings-main-font"
                  className="text-xs font-medium text-slate-300"
                >
                  메인 자막 글자 크기
                </label>
                <div className="flex items-center gap-3">
                  <input
                    id="settings-main-font"
                    type="range"
                    min={CAPTION_FONT_MIN}
                    max={CAPTION_FONT_MAX}
                    step={CAPTION_FONT_STEP}
                    value={draft.captionFontSize}
                    onChange={(e) =>
                      setDraft((prev) => ({
                        ...prev,
                        captionFontSize: Number(e.target.value),
                      }))
                    }
                    className="w-44 accent-cyan-400 cursor-pointer"
                  />
                  <span className="w-12 text-right text-xs font-semibold text-slate-200 tabular-nums">
                    {draft.captionFontSize}px
                  </span>
                </div>
              </div>

              <div className="flex items-center justify-between gap-4">
                <label
                  htmlFor="settings-bar-height"
                  className="text-xs font-medium text-slate-300"
                >
                  자막바 높이 (84~420px)
                </label>
                <div className="flex items-center gap-3">
                  <input
                    id="settings-bar-height"
                    type="range"
                    min={CAPTION_BAR_HEIGHT_MIN}
                    max={CAPTION_BAR_HEIGHT_MAX}
                    step={4}
                    value={draft.captionBarHeight}
                    onChange={(e) =>
                      setDraft((prev) => ({
                        ...prev,
                        captionBarHeight: Number(e.target.value),
                      }))
                    }
                    className="w-44 accent-cyan-400 cursor-pointer"
                  />
                  <span className="w-12 text-right text-xs font-semibold text-slate-200 tabular-nums">
                    {draft.captionBarHeight}px
                  </span>
                </div>
              </div>

              <div className="flex items-center justify-between gap-4">
                <label
                  htmlFor="settings-bar-font"
                  className="text-xs font-medium text-slate-300"
                >
                  자막바 글자 크기 (12~40px)
                </label>
                <div className="flex items-center gap-3">
                  <input
                    id="settings-bar-font"
                    type="range"
                    min={CAPTION_BAR_FONT_MIN}
                    max={CAPTION_BAR_FONT_MAX}
                    step={CAPTION_BAR_FONT_STEP}
                    value={draft.captionBarFontSize}
                    onChange={(e) =>
                      setDraft((prev) => ({
                        ...prev,
                        captionBarFontSize: Number(e.target.value),
                      }))
                    }
                    className="w-44 accent-cyan-400 cursor-pointer"
                  />
                  <span className="w-12 text-right text-xs font-semibold text-slate-200 tabular-nums">
                    {draft.captionBarFontSize}px
                  </span>
                </div>
              </div>

              <label className="flex items-center justify-between rounded-lg border border-slate-400/10 bg-[#090D16]/70 px-3 py-2 text-xs text-slate-200 cursor-pointer">
                <span>자막바 항상 위 고정</span>
                <input
                  type="checkbox"
                  checked={draft.alwaysOnTopBar}
                  onChange={(e) =>
                    setDraft((prev) => ({
                      ...prev,
                      alwaysOnTopBar: e.target.checked,
                    }))
                  }
                  className="h-4 w-4 accent-cyan-400 cursor-pointer"
                />
              </label>
            </div>

            <div className="grid gap-3 pt-1 sm:grid-cols-2">
              <div>
                <label
                  htmlFor="settings-source-lang"
                  className="mb-1 block text-xs font-medium text-slate-300"
                >
                  원문 언어 힌트
                </label>
                <select
                  id="settings-source-lang"
                  value={draft.sourceLanguageHint}
                  onChange={(e) =>
                    setDraft((prev) => ({
                      ...prev,
                      sourceLanguageHint: e.target.value,
                    }))
                  }
                  className="w-full rounded-lg border border-slate-400/20 bg-[#090D16] px-3 py-1.5 text-xs text-slate-100 outline-none"
                >
                  {SOURCE_LANGUAGE_OPTIONS.map((opt) => (
                    <option key={opt.code || "auto"} value={opt.code}>
                      {opt.name}
                    </option>
                  ))}
                </select>
              </div>
              <div>
                <label
                  htmlFor="settings-target-lang"
                  className="mb-1 block text-xs font-medium text-slate-300"
                >
                  번역 대상 언어
                </label>
                <select
                  id="settings-target-lang"
                  value={draft.targetLanguage}
                  onChange={(e) =>
                    setDraft((prev) => ({
                      ...prev,
                      targetLanguage: e.target.value,
                    }))
                  }
                  className="w-full rounded-lg border border-slate-400/20 bg-[#090D16] px-3 py-1.5 text-xs text-slate-100 outline-none"
                >
                  {TARGET_LANGUAGE_OPTIONS.map((opt) => (
                    <option key={opt.code} value={opt.code}>
                      {opt.name}
                    </option>
                  ))}
                </select>
              </div>
            </div>
          </section>

          {errorMessage && (
            <div
              role="alert"
              className="rounded-xl border border-rose-500/35 bg-rose-500/15 px-4 py-2.5 text-xs text-rose-200"
            >
              {errorMessage}
            </div>
          )}
        </div>

        <div className="flex shrink-0 items-center justify-end gap-2 border-t border-slate-400/15 bg-[#0F1624] px-6 py-3.5">
          <button
            type="button"
            onClick={handleClose}
            className="rounded-lg border border-slate-400/20 bg-transparent px-4 py-2 text-xs font-medium text-slate-300 hover:bg-slate-800 cursor-pointer"
          >
            취소
          </button>
          <button
            type="button"
            disabled={saving}
            onClick={() => void handleSubmit()}
            className="rounded-lg bg-emerald-500 px-5 py-2 text-xs font-semibold text-slate-950 hover:bg-emerald-400 disabled:opacity-50 cursor-pointer"
          >
            {saving ? "저장 중..." : "저장"}
          </button>
        </div>
      </div>
    </div>
  );
}
