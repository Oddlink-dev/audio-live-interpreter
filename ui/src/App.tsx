import { useCallback, useEffect, useRef, useState } from "react";
import { subscribeAliEvents, tauriClient } from "./api/tauriClient";
import { AudioRoutingPrompt } from "./components/AudioRoutingPrompt";
import { CaptionBarView } from "./components/CaptionBarView";
import { GlossaryWindow } from "./components/GlossaryWindow";
import { HeaderBar } from "./components/HeaderBar";
import { OverwriteConfirmModal } from "./components/OverwriteConfirmModal";
import { SettingsModal } from "./components/SettingsModal";
import { StatusFooter } from "./components/StatusFooter";
import { TranscriptPane } from "./components/TranscriptPane";
import { useAutoFollow } from "./hooks/useAutoFollow";
import { useCaptionBarWindow } from "./hooks/useCaptionBarWindow";
import {
  DEFAULT_SETTINGS,
  MAX_GLOSSARY_ITEMS,
  MAX_GLOSSARY_TEXT_LEN,
  type AudioDevicesDto,
  type CablePromptDto,
  type CaptionRowDto,
  type EngineId,
  type EngineOptionDto,
  type ManualSaveCheckDto,
  type OutputMode,
  type SecretStatusDto,
  type SettingsDto,
  type TelemetryDto,
} from "./types/ali";

function mergeUpsertedRows(
  prev: CaptionRowDto[],
  incoming: CaptionRowDto[],
): CaptionRowDto[] {
  if (incoming.length === 0) return prev;
  const next = prev.slice();
  const indexById = new Map<string, number>();
  for (let i = 0; i < next.length; i += 1) {
    indexById.set(next[i].sentenceId, i);
  }
  for (const row of incoming) {
    const existingIdx = indexById.get(row.sentenceId);
    if (existingIdx !== undefined) {
      next[existingIdx] = row;
    } else {
      indexById.set(row.sentenceId, next.length);
      next.push(row);
    }
  }
  return next;
}

export function App() {
  const { windowMode, exitCaptionBar } = useCaptionBarWindow();

  const [settings, setSettings] = useState<SettingsDto>(DEFAULT_SETTINGS);
  const [engines, setEngines] = useState<EngineOptionDto[]>([
    { id: "cohere", displayName: "Cohere Transcribe 2 Nano (원격 서버 · 번역)" },
    { id: "soniox", displayName: "Soniox (실시간 번역)" },
    { id: "fake", displayName: "가짜 엔진 (데모/테스트)" },
  ]);
  const [devices, setDevices] = useState<AudioDevicesDto>({
    capture: [],
    render: [],
  });
  const [secrets, setSecrets] = useState<SecretStatusDto>({
    hasSonioxKey: false,
    hasRemoteToken: false,
  });
  const [resolvedMinutesDir, setResolvedMinutesDir] = useState<string>("");
  const [cablePrompt, setCablePrompt] = useState<CablePromptDto | null>(null);
  const [rows, setRows] = useState<CaptionRowDto[]>([]);
  const [revision, setRevision] = useState<number>(0);
  const [isRunning, setIsRunning] = useState<boolean>(false);
  const [isBusy, setIsBusy] = useState<boolean>(false);
  const [isViewingLoadedMinutes, setIsViewingLoadedMinutes] =
    useState<boolean>(false);
  const [transmitStatusText, setTransmitStatusText] = useState<string>(
    "로컬 · 외부 전송 안 함",
  );
  const [telemetry, setTelemetry] = useState<TelemetryDto | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [isSettingsOpen, setIsSettingsOpen] = useState<boolean>(false);
  const [isFullscreen, setIsFullscreen] = useState<boolean>(false);
  const [pendingOverwriteSave, setPendingOverwriteSave] =
    useState<ManualSaveCheckDto | null>(null);
  const [confirmingSave, setConfirmingSave] = useState<boolean>(false);

  const mainViewportRef = useRef<HTMLDivElement | null>(null);
  const mainContentRef = useRef<HTMLDivElement | null>(null);

  const {
    showLatestButton: showMainLatestButton,
    jumpToLatest: jumpMainToLatest,
    pauseFollow: pauseMainFollow,
    resumeFollow: resumeMainFollow,
  } = useAutoFollow({
    viewportRef: mainViewportRef,
    contentRef: mainContentRef,
    deps: [rows, revision, settings.captionFontSize, windowMode],
    initialFollowing: true,
  });

  const lastRevisionRef = useRef<number>(0);
  const settingsRef = useRef<SettingsDto>(settings);
  settingsRef.current = settings;
  const glossaryQueueRef = useRef<Promise<void>>(Promise.resolve());

  const applyBootstrap = useCallback(async () => {
    const boot = await tauriClient.getBootstrapState();
    setSettings(boot.settings);
    setEngines(boot.engines);
    setDevices(boot.devices);
    setSecrets(boot.secrets);
    setResolvedMinutesDir(boot.resolvedMinutesDir);
    setCablePrompt(
      boot.cablePrompt.kind === "none" ? null : boot.cablePrompt,
    );
    setRows(boot.rows);
    setIsRunning(boot.isRunning);
    setIsViewingLoadedMinutes(boot.isViewingLoadedMinutes);
    setTransmitStatusText(boot.transmitStatusText);
    if (boot.initialNotices.length > 0) {
      setNotice(boot.initialNotices.join(" / "));
    }
    if (boot.isViewingLoadedMinutes) {
      pauseMainFollow(true);
    }
  }, [pauseMainFollow]);

  useEffect(() => {
    void applyBootstrap();

    let unlisten: (() => void) | undefined;
    let active = true;

    void subscribeAliEvents(
      windowMode === "glossary"
        ? {
            onSettingsUpdated: (payload) => {
              setSettings(payload.settings);
              setResolvedMinutesDir(payload.resolvedMinutesDir);
              setTransmitStatusText(payload.transmitStatusText);
            },
          }
        : {
            onCaptionUpsert: (payload) => {
              if (payload.revision < lastRevisionRef.current) return;
              lastRevisionRef.current = payload.revision;
              setRevision(payload.revision);
              setRows((prev) => mergeUpsertedRows(prev, payload.rows));
            },
            onCaptionReset: (payload) => {
              if (payload.revision < lastRevisionRef.current) return;
              lastRevisionRef.current = payload.revision;
              setRevision(payload.revision);
              setRows(payload.rows);
              setIsViewingLoadedMinutes(payload.isViewingLoadedMinutes);
              if (payload.isViewingLoadedMinutes) {
                pauseMainFollow(true);
              } else {
                resumeMainFollow();
              }
            },
            onTelemetry: (payload) => {
              setTelemetry(payload);
              setIsRunning(payload.running);
              if (payload.transmitStatusText) {
                setTransmitStatusText(payload.transmitStatusText);
              }
            },
            onNotice: (payload) => {
              if (payload.message) {
                setNotice(payload.message);
              }
            },
            onDevicesChanged: (payload) => {
              setDevices(payload);
            },
            onSettingsUpdated: (payload) => {
              setSettings(payload.settings);
              setResolvedMinutesDir(payload.resolvedMinutesDir);
              setTransmitStatusText(payload.transmitStatusText);
            },
            onSecretsUpdated: (payload) => {
              setSecrets(payload);
            },
            onCaptionBarMode: (payload) => {
              if (payload.active) {
                resumeMainFollow();
              }
            },
          },
    ).then((fn) => {
      if (active) {
        unlisten = fn;
      } else {
        fn();
      }
    });

    return () => {
      active = false;
      unlisten?.();
    };
  }, [applyBootstrap, pauseMainFollow, resumeMainFollow, windowMode]);

  useEffect(() => {
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === "Escape" && windowMode === "caption-bar") {
        const activeTag = document.activeElement?.tagName;
        if (activeTag === "INPUT" || activeTag === "TEXTAREA") {
          return;
        }
        event.preventDefault();
        void exitCaptionBar();
        return;
      }
      if (event.key === "F11" && windowMode === "main") {
        event.preventDefault();
        void tauriClient.toggleFullscreen().then(setIsFullscreen);
      }
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, [exitCaptionBar, windowMode]);

  const handleToggleStartStop = async () => {
    setIsBusy(true);
    try {
      if (isRunning) {
        const res = await tauriClient.stopSession();
        if (res.notice) setNotice(res.notice);
      } else {
        resumeMainFollow();
        const res = await tauriClient.startSession();
        if (res.ok) {
          setIsViewingLoadedMinutes(false);
        }
        if (res.notice) setNotice(res.notice);
      }
    } finally {
      setIsBusy(false);
    }
  };

  const handleChangeEngine = async (engineId: EngineId) => {
    const res = await tauriClient.updateSettings({ engineId });
    if (res.settings) setSettings(res.settings);
    if (res.resolvedMinutesDir) setResolvedMinutesDir(res.resolvedMinutesDir);
    if (res.notice) setNotice(res.notice);
  };

  const handleChangeOutputMode = async (mode: OutputMode) => {
    const res = await tauriClient.setOutputMode(mode);
    if (res.settings) {
      setSettings(res.settings);
    } else if (res.ok) {
      setSettings((prev) => ({ ...prev, outputMode: mode }));
    }
    if (res.notice) setNotice(res.notice);
  };

  const handleChangeFontSize = async (nextSize: number) => {
    const res = await tauriClient.updateSettings({ captionFontSize: nextSize });
    if (res.settings) {
      setSettings(res.settings);
    } else if (res.ok) {
      setSettings((prev) => ({ ...prev, captionFontSize: nextSize }));
    }
    if (res.notice) setNotice(res.notice);
  };

  const handleChangeLanguages = async (sourceHint: string, target: string) => {
    const res = await tauriClient.setLanguages(sourceHint, target);
    if (res.settings) {
      setSettings(res.settings);
    } else if (res.ok) {
      setSettings((prev) => ({
        ...prev,
        sourceLanguageHint: sourceHint,
        targetLanguage: target,
      }));
    }
    if (res.notice) setNotice(res.notice);
  };

  const handleOpenMinutes = async () => {
    const res = await tauriClient.pickAndOpenMinutes();
    if (res.notice) setNotice(res.notice);
  };

  const handleSaveMinutes = async () => {
    const check = await tauriClient.pickAndCheckMinutesSave();
    if (check.notice) setNotice(check.notice);
    if (!check.hasContent || !check.selectedPath) return;

    if (check.existingPaths.length > 0) {
      setPendingOverwriteSave(check);
      return;
    }

    const res = await tauriClient.confirmSaveMinutes(check.selectedPath);
    if (res.notice) setNotice(res.notice);
  };

  const handleConfirmOverwrite = async (selectedPath: string) => {
    setConfirmingSave(true);
    try {
      const res = await tauriClient.confirmSaveMinutes(selectedPath);
      if (res.notice) setNotice(res.notice);
      setPendingOverwriteSave(null);
    } finally {
      setConfirmingSave(false);
    }
  };

  const handleExportExcel = async () => {
    const res = await tauriClient.pickAndExportExcel();
    if (res.notice) setNotice(res.notice);
  };

  const handleOpenMeetingFolder = async () => {
    const res = await tauriClient.openMeetingFolder();
    if (res.notice) setNotice(res.notice);
  };

  const handleEnterCaptionBar = async () => {
    const res = await tauriClient.enterCaptionBar();
    if (!res.ok && res.notice) setNotice(res.notice);
  };

  const handleToggleFullscreen = async () => {
    const next = await tauriClient.toggleFullscreen();
    setIsFullscreen(next);
  };

  const handleRespondAudioRouting = async (accept: boolean) => {
    setCablePrompt(null);
    const res = await tauriClient.respondAudioRouting(accept);
    if (res.notice) setNotice(res.notice);
  };

  const handleOpenVbcableDownload = async () => {
    setCablePrompt(null);
    const res = await tauriClient.openVbcableDownload();
    if (res.notice) setNotice(res.notice);
  };

  const handleOpenGlossary = async () => {
    const res = await tauriClient.openGlossaryWindow();
    if (res.notice) setNotice(res.notice);
  };

  const handleQuickGlossaryAdd = useCallback(
    (rawWrong: string, rawCorrect: string): Promise<void> => {
      const wrong = rawWrong.trim().slice(0, MAX_GLOSSARY_TEXT_LEN);
      const correct = rawCorrect.trim().slice(0, MAX_GLOSSARY_TEXT_LEN);
      if (!wrong || !correct || wrong === correct) {
        return Promise.resolve();
      }

      const task = glossaryQueueRef.current.then(async () => {
        const currentSettings = settingsRef.current;
        const key = wrong.toLowerCase();
        const filtered = currentSettings.glossaryEntries.filter(
          (item) => item.wrong.toLowerCase() !== key,
        );
        if (filtered.length >= MAX_GLOSSARY_ITEMS) {
          setNotice(
            `교정 규칙은 최대 ${MAX_GLOSSARY_ITEMS}개까지 등록할 수 있습니다. 용어사전에서 기존 항목을 삭제한 뒤 추가하세요.`,
          );
          return;
        }

        const nextEntries = [{ wrong, correct }, ...filtered];
        const saveRes = await tauriClient.updateSettings({
          glossaryEntries: nextEntries,
        });
        if (!saveRes.ok) {
          setNotice(saveRes.notice ?? "용어사전에 규칙을 저장하지 못했습니다.");
          return;
        }
        const applied: SettingsDto = saveRes.settings ?? {
          ...currentSettings,
          glossaryEntries: nextEntries,
        };
        settingsRef.current = applied;
        setSettings(applied);

        const applyRes = await tauriClient.applyGlossaryToCurrentCaptions();
        if (applyRes.ok && applyRes.notice) {
          setNotice(`용어사전 등록: "${wrong}" → "${correct}" · ${applyRes.notice}`);
        } else if (applyRes.ok) {
          setNotice(`용어사전 등록: "${wrong}" → "${correct}"`);
        } else {
          setNotice(
            `용어사전 등록됨: "${wrong}" → "${correct}" (향후 자막부터 적용)`,
          );
        }
      });

      glossaryQueueRef.current = task.catch(() => undefined);
      return task;
    },
    [],
  );

  const glossaryCount =
    settings.glossaryEntries.length + settings.glossaryHints.length;

  if (windowMode === "glossary") {
    return (
      <GlossaryWindow
        settings={settings}
        onSettingsUpdated={(next) => setSettings(next)}
      />
    );
  }

  if (windowMode === "caption-bar") {
    return (
      <CaptionBarView
        rows={rows}
        revision={revision}
        settings={settings}
        isRunning={isRunning}
        isBusy={isBusy}
        notice={notice}
        onDismissNotice={() => setNotice(null)}
        onToggleStartStop={() => void handleToggleStartStop()}
        onChangeLanguages={(src, tgt) => void handleChangeLanguages(src, tgt)}
        onSettingsUpdated={(next) => setSettings(next)}
        onOpenGlossary={() => void handleOpenGlossary()}
        onOpenMeetingFolder={() => void handleOpenMeetingFolder()}
        onQuickGlossaryAdd={handleQuickGlossaryAdd}
      />
    );
  }

  return (
    <div className="flex h-screen w-screen flex-col overflow-hidden bg-[#090D16] text-slate-100">
      <HeaderBar
        isRunning={isRunning}
        isBusy={isBusy}
        isViewingLoadedMinutes={isViewingLoadedMinutes}
        isFullscreen={isFullscreen}
        engineId={settings.engineId}
        engines={engines}
        outputMode={settings.outputMode}
        captionFontSize={settings.captionFontSize}
        glossaryCount={glossaryCount}
        onToggleStartStop={() => void handleToggleStartStop()}
        onChangeEngine={(id) => void handleChangeEngine(id)}
        onChangeOutputMode={(mode) => void handleChangeOutputMode(mode)}
        onChangeFontSize={(size) => void handleChangeFontSize(size)}
        onOpenMinutes={() => void handleOpenMinutes()}
        onSaveMinutes={() => void handleSaveMinutes()}
        onExportExcel={() => void handleExportExcel()}
        onOpenMeetingFolder={() => void handleOpenMeetingFolder()}
        onEnterCaptionBar={() => void handleEnterCaptionBar()}
        onOpenGlossary={() => void handleOpenGlossary()}
        onOpenSettings={() => setIsSettingsOpen(true)}
        onToggleFullscreen={() => void handleToggleFullscreen()}
      />

      <TranscriptPane
        rows={rows}
        captionFontSize={settings.captionFontSize}
        sourceLanguageHint={settings.sourceLanguageHint}
        targetLanguage={settings.targetLanguage}
        isViewingLoadedMinutes={isViewingLoadedMinutes}
        viewportRef={mainViewportRef}
        contentRef={mainContentRef}
        showLatestButton={showMainLatestButton}
        onJumpToLatest={jumpMainToLatest}
        onChangeLanguages={(src, tgt) => void handleChangeLanguages(src, tgt)}
        onQuickGlossaryAdd={handleQuickGlossaryAdd}
      />

      <StatusFooter
        telemetry={telemetry}
        transmitStatusText={transmitStatusText}
        notice={notice}
        onDismissNotice={() => setNotice(null)}
      />

      <SettingsModal
        isOpen={isSettingsOpen}
        settings={settings}
        devices={devices}
        secrets={secrets}
        resolvedMinutesDir={resolvedMinutesDir}
        onClose={() => setIsSettingsOpen(false)}
        onDevicesRefreshed={setDevices}
        onSecretsUpdated={setSecrets}
        onSettingsApplied={(next, nextDir) => {
          setSettings(next);
          if (nextDir) setResolvedMinutesDir(nextDir);
        }}
        onShowNotice={setNotice}
      />

      <AudioRoutingPrompt
        prompt={cablePrompt}
        onRespondRouting={(accept) => void handleRespondAudioRouting(accept)}
        onOpenDownload={() => void handleOpenVbcableDownload()}
        onDismiss={() => setCablePrompt(null)}
      />

      <OverwriteConfirmModal
        pendingSave={pendingOverwriteSave}
        confirming={confirmingSave}
        onConfirm={(selectedPath) => void handleConfirmOverwrite(selectedPath)}
        onCancel={() => setPendingOverwriteSave(null)}
      />
    </div>
  );
}

export default App;
