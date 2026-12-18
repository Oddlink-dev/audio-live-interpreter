import { memo, useEffect, useRef, useState, type PointerEvent as ReactPointerEvent } from "react";
import {
  AlertCircle,
  BookMarked,
  FolderOpen,
  GripVertical,
  Maximize2,
  Pin,
  PinOff,
  Play,
  Square,
  X,
} from "lucide-react";
import { tauriClient } from "../api/tauriClient";
import { useAutoFollow } from "../hooks/useAutoFollow";
import { EditableCaptionText } from "./EditableCaptionText";
import {
  CAPTION_BAR_FONT_MAX,
  CAPTION_BAR_FONT_MIN,
  CAPTION_BAR_FONT_STEP,
  CAPTION_BAR_HEIGHT_MAX,
  CAPTION_BAR_HEIGHT_MIN,
  CAPTION_BAR_HEIGHT_STEP,
  clampCaptionBarFontSize,
  clampCaptionBarHeight,
  SOURCE_LANGUAGE_OPTIONS,
  TARGET_LANGUAGE_OPTIONS,
  type CaptionRowDto,
  type SettingsDto,
} from "../types/ali";

export interface CaptionBarViewProps {
  rows: CaptionRowDto[];
  revision: number;
  settings: SettingsDto;
  isRunning: boolean;
  isBusy?: boolean;
  notice?: string | null;
  onDismissNotice?: () => void;
  onToggleStartStop: () => void;
  onChangeLanguages: (sourceHint: string, target: string) => void;
  onSettingsUpdated?: (next: SettingsDto) => void;
  onStartNorthResize?: () => void;
  onOpenGlossary?: () => void;
  onOpenMeetingFolder?: () => void;
  onQuickGlossaryAdd?: (wrong: string, correct: string) => Promise<void> | void;
}

interface BarCaptionItemProps {
  row: CaptionRowDto;
  fontSize: number;
  onQuickGlossaryAdd?: (wrong: string, correct: string) => Promise<void> | void;
}

const BarCaptionItem = memo(function BarCaptionItem({
  row,
  fontSize,
  onQuickGlossaryAdd,
}: BarCaptionItemProps) {
  const isSourcePartial = row.sourceState === "Partial";
  const isTargetPartial =
    row.translationState === "Partial" || row.translationState === "Pending";

  const hasTargetText = Boolean(row.targetText?.trim());
  const targetDisplay =
    row.translationState === "Pending"
      ? row.targetText?.trim() || "번역 중..."
      : row.translationState === "NotProvided"
        ? ""
        : row.targetText ?? "";

  return (
    <div
      data-sentence-id={row.sentenceId}
      className="flex flex-col gap-0.5 text-center"
    >
      <p
        style={{ fontSize: `${fontSize}px`, lineHeight: 1.35 }}
        className={`ali-bar-shadow m-0 break-words text-[#E2E8F0] ${
          isSourcePartial ? "italic opacity-80" : ""
        }`}
      >
        <EditableCaptionText
          text={row.sourceText}
          onCommitWord={onQuickGlossaryAdd}
        />
      </p>
      {targetDisplay && (
        <p
          style={{ fontSize: `${fontSize}px`, lineHeight: 1.35 }}
          className={`ali-bar-shadow m-0 break-words font-semibold text-[#FDE047] ${
            isTargetPartial ? "italic opacity-85" : ""
          }`}
        >
          <EditableCaptionText
            text={targetDisplay}
            disabled={!hasTargetText}
            onCommitWord={onQuickGlossaryAdd}
          />
        </p>
      )}
    </div>
  );
});

export function CaptionBarView({
  rows,
  revision,
  settings,
  isRunning,
  isBusy = false,
  notice = null,
  onDismissNotice,
  onToggleStartStop,
  onChangeLanguages,
  onSettingsUpdated,
  onStartNorthResize,
  onOpenGlossary,
  onOpenMeetingFolder,
  onQuickGlossaryAdd,
}: CaptionBarViewProps) {
  const viewportRef = useRef<HTMLDivElement | null>(null);
  const contentRef = useRef<HTMLDivElement | null>(null);
  const settingsRef = useRef<SettingsDto>(settings);
  settingsRef.current = settings;
  const [isDraggingNorth, setIsDraggingNorth] = useState(false);
  const previewChainRef = useRef<Promise<unknown>>(Promise.resolve());
  const northDragRef = useRef<{
    pointerId: number;
    startScreenY: number;
    startHeight: number;
    lastHeight: number;
    hasPreviewed: boolean;
    pendingHeight: number | null;
    rafId: number | null;
  } | null>(null);

  useEffect(() => {
    return () => {
      const drag = northDragRef.current;
      northDragRef.current = null;
      if (drag?.rafId !== null && drag?.rafId !== undefined) {
        window.cancelAnimationFrame(drag.rafId);
      }
      if (drag && (drag.lastHeight !== drag.startHeight || drag.hasPreviewed)) {
        const finalHeight = drag.lastHeight;
        void previewChainRef.current.finally(() => {
          void tauriClient.setCaptionBarHeight(finalHeight).finally(() => {
            tauriClient.setNorthResizeInProgress(false);
          });
        });
      } else {
        tauriClient.setNorthResizeInProgress(false);
      }
    };
  }, []);

  const { showLatestButton, jumpToLatest } = useAutoFollow({
    viewportRef,
    contentRef,
    deps: [
      rows,
      revision,
      settings.captionBarFontSize,
      settings.captionBarHeight,
    ],
    initialFollowing: true,
  });

  const handleStepHeight = async (delta: number) => {
    const nextHeight = clampCaptionBarHeight(settings.captionBarHeight + delta);
    const result = await tauriClient.setCaptionBarHeight(nextHeight);
    if (result.settings && onSettingsUpdated) {
      onSettingsUpdated(result.settings);
    } else if (result.ok && onSettingsUpdated) {
      onSettingsUpdated({ ...settings, captionBarHeight: nextHeight });
    }
  };

  const handleStepFontSize = async (delta: number) => {
    const nextFont = clampCaptionBarFontSize(
      settings.captionBarFontSize + delta,
    );
    const result = await tauriClient.updateSettings({
      captionBarFontSize: nextFont,
    });
    if (result.settings && onSettingsUpdated) {
      onSettingsUpdated(result.settings);
    } else if (result.ok && onSettingsUpdated) {
      onSettingsUpdated({ ...settings, captionBarFontSize: nextFont });
    }
  };

  const handleTogglePin = async () => {
    const nextPin = !settings.alwaysOnTopBar;
    const result = await tauriClient.setCaptionBarPin(nextPin);
    if (result.settings && onSettingsUpdated) {
      onSettingsUpdated(result.settings);
    } else if (result.ok && onSettingsUpdated) {
      onSettingsUpdated({ ...settings, alwaysOnTopBar: nextPin });
    }
  };

  const handleExitBar = async () => {
    await tauriClient.exitCaptionBar();
  };

  const handleOpenGlossary = async () => {
    if (onOpenGlossary) {
      onOpenGlossary();
      return;
    }
    await tauriClient.openGlossaryWindow();
  };

  const handleOpenMeetingFolder = async () => {
    if (onOpenMeetingFolder) {
      onOpenMeetingFolder();
      return;
    }
    await tauriClient.openMeetingFolder();
  };

  const glossaryCount =
    settings.glossaryEntries.length + settings.glossaryHints.length;

  const handleNorthPointerDown = (e: ReactPointerEvent<HTMLDivElement>) => {
    if (e.button !== 0 || northDragRef.current !== null) return;
    if (!Number.isFinite(e.screenY)) return;
    e.preventDefault();
    e.stopPropagation();

    if (onStartNorthResize) {
      onStartNorthResize();
      return;
    }

    try {
      e.currentTarget.setPointerCapture?.(e.pointerId);
    } catch {
      // Ignore in synthetic test environments without active pointer capture.
    }

    const startHeight = clampCaptionBarHeight(settingsRef.current.captionBarHeight);
    northDragRef.current = {
      pointerId: e.pointerId,
      startScreenY: e.screenY,
      startHeight,
      lastHeight: startHeight,
      hasPreviewed: false,
      pendingHeight: null,
      rafId: null,
    };
    setIsDraggingNorth(true);
    tauriClient.setNorthResizeInProgress(true);
  };

  const handleNorthPointerMove = (e: ReactPointerEvent<HTMLDivElement>) => {
    const drag = northDragRef.current;
    if (!drag || drag.pointerId !== e.pointerId) return;
    if (!Number.isFinite(e.screenY)) return;

    const deltaY = drag.startScreenY - e.screenY;
    const nextHeight = clampCaptionBarHeight(drag.startHeight + deltaY);
    if (nextHeight === drag.lastHeight) return;

    drag.lastHeight = nextHeight;
    drag.pendingHeight = nextHeight;
    if (onSettingsUpdated) {
      onSettingsUpdated({ ...settingsRef.current, captionBarHeight: nextHeight });
    }

    if (drag.rafId === null) {
      drag.rafId = window.requestAnimationFrame(() => {
        const cur = northDragRef.current;
        if (!cur) return;
        cur.rafId = null;
        if (cur.pendingHeight !== null) {
          const targetH = cur.pendingHeight;
          cur.pendingHeight = null;
          cur.hasPreviewed = true;
          previewChainRef.current = previewChainRef.current.then(() =>
            tauriClient.previewCaptionBarHeight(targetH),
          );
        }
      });
    }
  };

  const handleNorthPointerEnd = (e: ReactPointerEvent<HTMLDivElement>) => {
    const drag = northDragRef.current;
    if (!drag || drag.pointerId !== e.pointerId) return;
    northDragRef.current = null;

    if (drag.rafId !== null) {
      window.cancelAnimationFrame(drag.rafId);
    }
    try {
      if (e.currentTarget.hasPointerCapture?.(drag.pointerId)) {
        e.currentTarget.releasePointerCapture(drag.pointerId);
      }
    } catch {
      // Ignore release errors when capture was already lost.
    }

    setIsDraggingNorth(false);

    if (drag.lastHeight !== drag.startHeight || drag.hasPreviewed) {
      const finalHeight = drag.lastHeight;
      void previewChainRef.current
        .then(() => tauriClient.setCaptionBarHeight(finalHeight))
        .then((result) => {
          if (result.settings && onSettingsUpdated) {
            onSettingsUpdated(result.settings);
          }
        })
        .finally(() => {
          // 최종 SetWindowPos 직후 발생하는 OS resize 이벤트가 syncCaptionBarBounds를 재호출하지 않도록 잠시 유예
          window.setTimeout(() => {
            if (northDragRef.current === null) {
              tauriClient.setNorthResizeInProgress(false);
            }
          }, 220);
        });
    } else {
      tauriClient.setNorthResizeInProgress(false);
    }
  };

  return (
    <div className="h-screen w-screen overflow-hidden bg-transparent p-0 select-none">
      <div
        className="flex h-full w-full flex-col overflow-hidden rounded-[12px] border border-white/15 text-slate-100 shadow-2xl"
        style={{ backgroundColor: "rgba(9, 13, 22, 0.88)" }}
      >
        <div
          role="separator"
          aria-orientation="horizontal"
          aria-label="자막바 상단 높이 조절 핸들"
          title="위아래로 드래그하여 자막바 높이 조절"
          onPointerDown={handleNorthPointerDown}
          onPointerMove={handleNorthPointerMove}
          onPointerUp={handleNorthPointerEnd}
          onPointerCancel={handleNorthPointerEnd}
          onLostPointerCapture={handleNorthPointerEnd}
          className={`group flex h-[10px] w-full shrink-0 cursor-ns-resize items-center justify-center touch-none transition-colors ${
            isDraggingNorth ? "bg-cyan-400/30" : "hover:bg-cyan-400/20"
          }`}
        >
          <span
            aria-hidden="true"
            className={`h-[3px] w-12 rounded-full transition-colors ${
              isDraggingNorth
                ? "bg-cyan-300"
                : "bg-slate-400/45 group-hover:bg-cyan-300/85"
            }`}
          />
        </div>

        {notice && (
          <div
            role="status"
            className="flex shrink-0 items-center justify-between gap-2 border-b border-amber-400/30 bg-amber-500/20 px-3 py-1 text-xs font-medium text-amber-100"
          >
            <div className="flex min-w-0 items-center gap-1.5">
              <AlertCircle className="h-3.5 w-3.5 shrink-0 text-amber-300" />
              <span className="truncate" title={notice}>
                {notice}
              </span>
            </div>
            {onDismissNotice && (
              <button
                type="button"
                aria-label="자막바 알림 닫기"
                onClick={onDismissNotice}
                className="shrink-0 rounded p-0.5 text-amber-200 hover:bg-amber-400/20 cursor-pointer"
              >
                <X className="h-3.5 w-3.5" />
              </button>
            )}
          </div>
        )}

        <div className="flex min-h-0 flex-1 items-center gap-2 px-2.5 pb-1.5">
          {/* Left compact rail: drag handle + start/stop */}
          <div className="flex shrink-0 items-center gap-1.5">
            <div
              data-tauri-drag-region
              title="드래그하여 자막바 이동"
              className="flex h-8 w-6 cursor-grab items-center justify-center rounded-md text-slate-400 hover:bg-white/10 hover:text-slate-200 active:cursor-grabbing"
            >
              <GripVertical className="h-4 w-4 pointer-events-none" />
            </div>

            <button
              type="button"
              onClick={onToggleStartStop}
              disabled={isBusy && !isRunning}
              className={`inline-flex h-8 items-center gap-1.5 rounded-full px-3 text-xs font-semibold transition-colors cursor-pointer disabled:cursor-not-allowed disabled:opacity-50 ${
                isRunning
                  ? "border border-rose-500/45 bg-rose-500/20 text-rose-200 hover:bg-rose-500/30"
                  : "bg-emerald-500 text-slate-950 hover:bg-emerald-400"
              }`}
            >
              {isRunning ? (
                <>
                  <span className="h-2 w-2 animate-pulse rounded-full bg-rose-400" />
                  <Square className="h-3 w-3 fill-current" />
                  <span>중지</span>
                </>
              ) : (
                <>
                  <Play className="h-3 w-3 fill-current" />
                  <span>시작</span>
                </>
              )}
            </button>
          </div>

          {/* Center expanding caption viewport */}
          <div className="relative h-full min-h-0 min-w-0 flex-1">
            <div
              ref={viewportRef}
              tabIndex={0}
              aria-label="자막바 자막 피드"
              className="ali-scroll h-full w-full overflow-y-auto px-2 outline-none"
              style={{ scrollBehavior: "auto" }}
            >
              <div ref={contentRef} className="flex flex-col gap-1 py-0.5 select-text">
                {rows.length === 0 ? (
                  <p
                    style={{
                      fontSize: `${Math.min(settings.captionBarFontSize, 16)}px`,
                    }}
                    className="ali-bar-shadow m-0 py-1 text-center text-slate-300/80"
                  >
                    통역 대기 중 — 실시간 자막이 여기에 표시됩니다
                  </p>
                ) : (
                  rows.map((row) => (
                    <BarCaptionItem
                      key={row.sentenceId}
                      row={row}
                      fontSize={settings.captionBarFontSize}
                      onQuickGlossaryAdd={onQuickGlossaryAdd}
                    />
                  ))
                )}
              </div>
            </div>

            {showLatestButton && (
              <button
                type="button"
                onClick={jumpToLatest}
                className="absolute right-1 bottom-1 z-20 inline-flex items-center gap-1 rounded-full border border-cyan-400/50 bg-[#111827]/95 px-2.5 py-1 text-[11px] font-semibold text-cyan-200 shadow-lg hover:bg-cyan-500/25 cursor-pointer"
              >
                <span>↓ 최신</span>
              </button>
            )}
          </div>

          {/* Right compact single-row controls */}
          <div className="flex shrink-0 items-center gap-1">
            <select
              aria-label="자막바 원문 언어"
              value={settings.sourceLanguageHint}
              onChange={(e) =>
                onChangeLanguages(e.target.value, settings.targetLanguage)
              }
              className="h-7 rounded-md border border-white/15 bg-slate-900/80 px-1.5 text-[11px] font-medium text-slate-100 outline-none cursor-pointer"
            >
              {SOURCE_LANGUAGE_OPTIONS.map((opt) => (
                <option
                  key={opt.code || "auto"}
                  value={opt.code}
                  className="bg-[#111827]"
                >
                  {opt.name}
                </option>
              ))}
            </select>

            <select
              aria-label="자막바 번역 언어"
              value={settings.targetLanguage}
              onChange={(e) =>
                onChangeLanguages(settings.sourceLanguageHint, e.target.value)
              }
              className="h-7 rounded-md border border-white/15 bg-slate-900/80 px-1.5 text-[11px] font-medium text-slate-100 outline-none cursor-pointer"
            >
              {TARGET_LANGUAGE_OPTIONS.map((opt) => (
                <option
                  key={opt.code}
                  value={opt.code}
                  className="bg-[#111827]"
                >
                  {opt.name}
                </option>
              ))}
            </select>

            <div
              role="group"
              aria-label="자막바 높이 조절"
              className="inline-flex h-7 items-center rounded-md border border-white/15 bg-slate-900/80 px-0.5"
            >
              <button
                type="button"
                aria-label="바 높이 줄이기"
                title="바 높이 줄이기 (-16px)"
                disabled={settings.captionBarHeight <= CAPTION_BAR_HEIGHT_MIN}
                onClick={() => void handleStepHeight(-CAPTION_BAR_HEIGHT_STEP)}
                className="rounded px-1.5 py-0.5 text-[11px] font-semibold text-slate-200 hover:bg-white/10 disabled:cursor-not-allowed disabled:opacity-40 cursor-pointer"
              >
                H−
              </button>
              <span
                aria-label="현재 자막바 높이"
                className="min-w-[26px] text-center text-[11px] font-medium text-slate-300 tabular-nums"
              >
                {settings.captionBarHeight}
              </span>
              <button
                type="button"
                aria-label="바 높이 키우기"
                title="바 높이 키우기 (+16px)"
                disabled={settings.captionBarHeight >= CAPTION_BAR_HEIGHT_MAX}
                onClick={() => void handleStepHeight(CAPTION_BAR_HEIGHT_STEP)}
                className="rounded px-1.5 py-0.5 text-[11px] font-semibold text-slate-200 hover:bg-white/10 disabled:cursor-not-allowed disabled:opacity-40 cursor-pointer"
              >
                H+
              </button>
            </div>

            <div
              role="group"
              aria-label="자막바 글자 크기 조절"
              className="inline-flex h-7 items-center rounded-md border border-white/15 bg-slate-900/80 px-0.5"
            >
              <button
                type="button"
                aria-label="자막바 글자 줄이기"
                title="글자 작게 (-2px)"
                disabled={settings.captionBarFontSize <= CAPTION_BAR_FONT_MIN}
                onClick={() => void handleStepFontSize(-CAPTION_BAR_FONT_STEP)}
                className="rounded px-1.5 py-0.5 text-[11px] font-semibold text-slate-200 hover:bg-white/10 disabled:cursor-not-allowed disabled:opacity-40 cursor-pointer"
              >
                A−
              </button>
              <span
                aria-label="현재 자막바 글자 크기"
                className="min-w-[20px] text-center text-[11px] font-medium text-slate-300 tabular-nums"
              >
                {settings.captionBarFontSize}
              </span>
              <button
                type="button"
                aria-label="자막바 글자 키우기"
                title="글자 크게 (+2px)"
                disabled={settings.captionBarFontSize >= CAPTION_BAR_FONT_MAX}
                onClick={() => void handleStepFontSize(CAPTION_BAR_FONT_STEP)}
                className="rounded px-1.5 py-0.5 text-[11px] font-semibold text-slate-200 hover:bg-white/10 disabled:cursor-not-allowed disabled:opacity-40 cursor-pointer"
              >
                A+
              </button>
            </div>

            <button
              type="button"
              aria-label="용어사전"
              onClick={() => void handleOpenGlossary()}
              title="실시간 단어 교정 용어사전 열기"
              className="inline-flex h-7 items-center gap-1 rounded-md border border-cyan-400/35 bg-cyan-500/15 px-2 text-[11px] font-semibold text-cyan-200 hover:bg-cyan-500/25 cursor-pointer"
            >
              <BookMarked className="h-3 w-3" />
              <span>용어사전</span>
              {glossaryCount > 0 && (
                <span className="rounded-full bg-cyan-400/25 px-1 text-[10px] tabular-nums">
                  {glossaryCount}
                </span>
              )}
            </button>

            <button
              type="button"
              aria-label="폴더 열기"
              onClick={() => void handleOpenMeetingFolder()}
              title="녹음(MP3)·회의록 저장 폴더 바로 열기"
              className="inline-flex h-7 items-center gap-1 rounded-md border border-amber-400/35 bg-amber-500/15 px-2 text-[11px] font-semibold text-amber-200 hover:bg-amber-500/25 cursor-pointer"
            >
              <FolderOpen className="h-3 w-3" />
              <span>폴더 열기</span>
            </button>

            <button
              type="button"
              aria-label="항상 위 고정"
              aria-pressed={settings.alwaysOnTopBar}
              title={settings.alwaysOnTopBar ? "항상 위 고정 해제" : "항상 위 고정"}
              onClick={() => void handleTogglePin()}
              className={`inline-flex h-7 w-7 items-center justify-center rounded-md border transition-colors cursor-pointer ${
                settings.alwaysOnTopBar
                  ? "border-cyan-400/50 bg-cyan-500/20 text-cyan-200"
                  : "border-white/15 bg-slate-900/80 text-slate-400 hover:text-slate-200"
              }`}
            >
              {settings.alwaysOnTopBar ? (
                <Pin className="h-3.5 w-3.5" />
              ) : (
                <PinOff className="h-3.5 w-3.5" />
              )}
            </button>

            <button
              type="button"
              onClick={() => void handleExitBar()}
              title="원래 창으로 돌아가기 (Esc)"
              className="inline-flex h-7 items-center gap-1 rounded-md border border-white/15 bg-slate-900/80 px-2 text-[11px] font-semibold text-slate-100 hover:bg-white/15 cursor-pointer"
            >
              <Maximize2 className="h-3 w-3" />
              <span>전체 창</span>
            </button>
          </div>
        </div>
      </div>
    </div>
  );
}
