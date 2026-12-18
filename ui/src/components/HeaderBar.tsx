import {
  BookMarked,
  FileSpreadsheet,
  FolderOpen,
  Maximize2,
  Minimize2,
  PanelBottom,
  Play,
  Save,
  Settings,
  Square,
  Upload,
} from "lucide-react";
import {
  CAPTION_FONT_MAX,
  CAPTION_FONT_MIN,
  CAPTION_FONT_STEP,
  clampCaptionFontSize,
  type EngineId,
  type EngineOptionDto,
  type OutputMode,
} from "../types/ali";

export interface HeaderBarProps {
  isRunning: boolean;
  isBusy: boolean;
  isViewingLoadedMinutes: boolean;
  isFullscreen: boolean;
  engineId: EngineId;
  engines: EngineOptionDto[];
  outputMode: OutputMode;
  captionFontSize: number;
  glossaryCount?: number;
  onToggleStartStop: () => void;
  onChangeEngine: (engineId: EngineId) => void;
  onChangeOutputMode: (mode: OutputMode) => void;
  onChangeFontSize: (nextSize: number) => void;
  onOpenMinutes: () => void;
  onSaveMinutes: () => void;
  onExportExcel: () => void;
  onOpenMeetingFolder: () => void;
  onEnterCaptionBar: () => void;
  onOpenGlossary?: () => void;
  onOpenSettings: () => void;
  onToggleFullscreen: () => void;
}

const OUTPUT_MODE_OPTIONS: ReadonlyArray<{ value: OutputMode; label: string }> = [
  { value: "CaptionOnly", label: "자막만" },
  { value: "SpeakerOnly", label: "스피커만" },
  { value: "Both", label: "둘 다" },
];

export function HeaderBar({
  isRunning,
  isBusy,
  isViewingLoadedMinutes,
  isFullscreen,
  engineId,
  engines,
  outputMode,
  captionFontSize,
  glossaryCount = 0,
  onToggleStartStop,
  onChangeEngine,
  onChangeOutputMode,
  onChangeFontSize,
  onOpenMinutes,
  onSaveMinutes,
  onExportExcel,
  onOpenMeetingFolder,
  onEnterCaptionBar,
  onOpenGlossary,
  onOpenSettings,
  onToggleFullscreen,
}: HeaderBarProps) {
  const engineLocked = isRunning || isBusy;
  const openLocked = isRunning || isBusy;
  const canDecreaseFont = captionFontSize > CAPTION_FONT_MIN;
  const canIncreaseFont = captionFontSize < CAPTION_FONT_MAX;

  return (
    <header className="shrink-0 border-b border-slate-400/15 bg-[#0F1624]/95 px-4 py-2.5">
      <div className="flex flex-wrap items-center justify-between gap-2.5">
        <div className="flex flex-wrap items-center gap-2.5">
          <button
            type="button"
            onClick={onToggleStartStop}
            disabled={isBusy && !isRunning}
            className={`inline-flex items-center gap-2 rounded-full px-4 py-1.5 text-sm font-semibold transition-all cursor-pointer disabled:cursor-not-allowed disabled:opacity-50 ${
              isRunning
                ? "border border-rose-500/45 bg-rose-500/15 text-rose-200 hover:bg-rose-500/25 shadow-[0_0_16px_rgba(244,63,94,0.18)]"
                : "bg-emerald-500 text-slate-950 hover:bg-emerald-400 shadow-[0_4px_16px_rgba(16,185,129,0.28)]"
            }`}
          >
            {isRunning ? (
              <>
                <span className="relative flex h-2.5 w-2.5">
                  <span className="absolute inline-flex h-full w-full animate-ping rounded-full bg-rose-400 opacity-75" />
                  <span className="relative inline-flex h-2.5 w-2.5 rounded-full bg-rose-500" />
                </span>
                <Square className="h-3.5 w-3.5 fill-current" />
                <span>통역 중지</span>
              </>
            ) : (
              <>
                <Play className="h-3.5 w-3.5 fill-current" />
                <span>통역 시작</span>
              </>
            )}
          </button>

          <div className="flex items-center gap-1.5 rounded-lg border border-slate-400/15 bg-[#161F30] px-2.5 py-1">
            <label
              htmlFor="header-engine-select"
              className="text-xs font-medium text-slate-400"
            >
              엔진
            </label>
            <select
              id="header-engine-select"
              aria-label="엔진 선택"
              value={engineId}
              disabled={engineLocked}
              onChange={(e) => onChangeEngine(e.target.value as EngineId)}
              className="max-w-[230px] bg-transparent text-xs font-medium text-slate-100 outline-none disabled:cursor-not-allowed disabled:opacity-50 cursor-pointer"
            >
              {engines.map((eng) => (
                <option
                  key={eng.id}
                  value={eng.id}
                  className="bg-[#111827] text-slate-100"
                >
                  {eng.displayName}
                </option>
              ))}
            </select>
          </div>

          <div
            role="group"
            aria-label="출력 모드"
            className="inline-flex items-center rounded-lg border border-slate-400/15 bg-[#111827] p-0.5"
          >
            {OUTPUT_MODE_OPTIONS.map((opt) => {
              const active = outputMode === opt.value;
              return (
                <button
                  key={opt.value}
                  type="button"
                  aria-pressed={active}
                  onClick={() => onChangeOutputMode(opt.value)}
                  className={`rounded-md px-2.5 py-1 text-xs font-medium transition-colors cursor-pointer ${
                    active
                      ? "bg-slate-700/90 text-white shadow-sm"
                      : "text-slate-400 hover:text-slate-200"
                  }`}
                >
                  {opt.label}
                </button>
              );
            })}
          </div>

          <div
            role="group"
            aria-label="자막 글자 크기"
            className="inline-flex items-center rounded-lg border border-slate-400/15 bg-[#111827] px-1 py-0.5"
          >
            <button
              type="button"
              aria-label="글자 작게"
              disabled={!canDecreaseFont}
              onClick={() =>
                onChangeFontSize(
                  clampCaptionFontSize(captionFontSize - CAPTION_FONT_STEP),
                )
              }
              className="rounded px-2 py-1 text-xs font-semibold text-slate-300 hover:bg-slate-800 hover:text-white disabled:cursor-not-allowed disabled:opacity-40 cursor-pointer"
            >
              A−
            </button>
            <span
              className="min-w-[28px] text-center text-xs font-semibold text-slate-200 tabular-nums"
              title="자막 글자 크기(px)"
            >
              {captionFontSize}
            </span>
            <button
              type="button"
              aria-label="글자 크게"
              disabled={!canIncreaseFont}
              onClick={() =>
                onChangeFontSize(
                  clampCaptionFontSize(captionFontSize + CAPTION_FONT_STEP),
                )
              }
              className="rounded px-2 py-1 text-xs font-semibold text-slate-300 hover:bg-slate-800 hover:text-white disabled:cursor-not-allowed disabled:opacity-40 cursor-pointer"
            >
              A+
            </button>
          </div>
        </div>

        <div className="flex flex-wrap items-center gap-1.5">
          <div className="inline-flex items-center gap-1 rounded-lg border border-slate-400/15 bg-[#111827] p-0.5">
            <button
              type="button"
              disabled={openLocked}
              onClick={onOpenMinutes}
              title="저장된 회의록 텍스트 파일 열기"
              className="inline-flex items-center gap-1.5 rounded-md px-2.5 py-1 text-xs font-medium text-slate-200 hover:bg-slate-800 disabled:cursor-not-allowed disabled:opacity-40 cursor-pointer"
            >
              <Upload className="h-3.5 w-3.5 text-slate-400" />
              <span>열기</span>
            </button>
            <button
              type="button"
              disabled={isBusy && !isRunning}
              onClick={onSaveMinutes}
              title="현재 회의록을 텍스트 파일로 저장"
              className="inline-flex items-center gap-1.5 rounded-md px-2.5 py-1 text-xs font-medium text-slate-200 hover:bg-slate-800 disabled:cursor-not-allowed disabled:opacity-40 cursor-pointer"
            >
              <Save className="h-3.5 w-3.5 text-slate-400" />
              <span>저장</span>
            </button>
            <button
              type="button"
              disabled={isBusy && !isRunning}
              onClick={onExportExcel}
              title="현재 회의록을 Excel(.xlsx)로 내보내기"
              className="inline-flex items-center gap-1.5 rounded-md px-2.5 py-1 text-xs font-medium text-slate-200 hover:bg-slate-800 disabled:cursor-not-allowed disabled:opacity-40 cursor-pointer"
            >
              <FileSpreadsheet className="h-3.5 w-3.5 text-emerald-400/80" />
              <span>엑셀</span>
            </button>
            <button
              type="button"
              aria-label="폴더 열기"
              onClick={onOpenMeetingFolder}
              title="녹음(MP3)·회의록 저장 폴더 바로 열기"
              className="inline-flex items-center gap-1.5 rounded-md px-2.5 py-1 text-xs font-medium text-amber-200 hover:bg-amber-500/15 cursor-pointer"
            >
              <FolderOpen className="h-3.5 w-3.5 text-amber-300" />
              <span>폴더 열기</span>
            </button>
          </div>

          {onOpenGlossary && (
            <button
              type="button"
              onClick={onOpenGlossary}
              title="실시간 오인식 교정 및 고유명사 용어사전 열기"
              className="inline-flex items-center gap-1.5 rounded-lg border border-slate-400/15 bg-[#161F30] px-3 py-1.5 text-xs font-medium text-slate-200 hover:bg-slate-800 cursor-pointer"
            >
              <BookMarked className="h-3.5 w-3.5 text-cyan-300" />
              <span>용어사전</span>
              {glossaryCount > 0 && (
                <span className="rounded-full bg-cyan-500/20 px-1.5 py-0.2 text-[10px] font-semibold text-cyan-200 tabular-nums">
                  {glossaryCount}
                </span>
              )}
            </button>
          )}

          <button
            type="button"
            disabled={isViewingLoadedMinutes}
            onClick={onEnterCaptionBar}
            title="화면 하단에 컴팩트 자막바 표시"
            className="inline-flex items-center gap-1.5 rounded-lg border border-cyan-500/30 bg-cyan-500/10 px-3 py-1.5 text-xs font-semibold text-cyan-300 hover:bg-cyan-500/20 disabled:cursor-not-allowed disabled:opacity-40 cursor-pointer"
          >
            <PanelBottom className="h-3.5 w-3.5" />
            <span>자막바</span>
          </button>

          <button
            type="button"
            onClick={onOpenSettings}
            title="설정"
            className="inline-flex items-center gap-1.5 rounded-lg border border-slate-400/15 bg-[#161F30] px-3 py-1.5 text-xs font-medium text-slate-200 hover:bg-slate-800 cursor-pointer"
          >
            <Settings className="h-3.5 w-3.5 text-slate-400" />
            <span>설정</span>
          </button>

          <button
            type="button"
            onClick={onToggleFullscreen}
            title="전체 화면 전환 (F11)"
            className="inline-flex items-center gap-1.5 rounded-lg border border-slate-400/15 bg-[#161F30] px-3 py-1.5 text-xs font-medium text-slate-200 hover:bg-slate-800 cursor-pointer"
          >
            {isFullscreen ? (
              <Minimize2 className="h-3.5 w-3.5 text-slate-400" />
            ) : (
              <Maximize2 className="h-3.5 w-3.5 text-slate-400" />
            )}
            <span>{isFullscreen ? "창모드" : "전체화면"}</span>
          </button>
        </div>
      </div>
    </header>
  );
}
