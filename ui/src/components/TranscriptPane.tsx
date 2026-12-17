import { memo, useRef, type RefObject } from "react";
import { BookOpenCheck, Headphones } from "lucide-react";
import { EditableCaptionText } from "./EditableCaptionText";
import {
  SOURCE_LANGUAGE_OPTIONS,
  TARGET_LANGUAGE_OPTIONS,
  type CaptionRowDto,
  type CaptionState,
  type TranslationState,
} from "../types/ali";

export interface TranscriptPaneProps {
  rows: CaptionRowDto[];
  captionFontSize: number;
  sourceLanguageHint: string;
  targetLanguage: string;
  isViewingLoadedMinutes: boolean;
  viewportRef: RefObject<HTMLDivElement | null>;
  contentRef: RefObject<HTMLDivElement | null>;
  showLatestButton: boolean;
  onJumpToLatest: () => void;
  onChangeLanguages: (sourceHint: string, target: string) => void;
  onQuickGlossaryAdd?: (wrong: string, correct: string) => Promise<void> | void;
}

function sourceStateBadge(state: CaptionState) {
  switch (state) {
    case "Partial":
      return (
        <span className="inline-flex items-center gap-1 rounded-full bg-cyan-500/15 px-2 py-0.5 text-[11px] font-medium text-cyan-300">
          <span className="h-1.5 w-1.5 animate-pulse rounded-full bg-cyan-400" />
          인식 중
        </span>
      );
    case "Interrupted":
      return (
        <span className="inline-flex items-center rounded-full bg-rose-500/15 px-2 py-0.5 text-[11px] font-medium text-rose-300">
          중단됨
        </span>
      );
    case "Final":
      return (
        <span className="inline-flex items-center rounded-full bg-emerald-500/10 px-2 py-0.5 text-[11px] font-medium text-emerald-300/90">
          확정
        </span>
      );
  }
}

function translationStateBadge(state: TranslationState) {
  switch (state) {
    case "Pending":
      return (
        <span className="inline-flex items-center gap-1 rounded-full bg-amber-500/15 px-2 py-0.5 text-[11px] font-medium text-amber-300">
          번역 대기
        </span>
      );
    case "Partial":
      return (
        <span className="inline-flex items-center gap-1 rounded-full bg-amber-500/15 px-2 py-0.5 text-[11px] font-medium text-amber-200">
          <span className="h-1.5 w-1.5 animate-pulse rounded-full bg-amber-300" />
          번역 중
        </span>
      );
    case "Interrupted":
      return (
        <span className="inline-flex items-center rounded-full bg-rose-500/15 px-2 py-0.5 text-[11px] font-medium text-rose-300">
          중단됨
        </span>
      );
    case "NotProvided":
      return (
        <span className="inline-flex items-center rounded-full bg-slate-700/60 px-2 py-0.5 text-[11px] font-medium text-slate-400">
          번역 없음
        </span>
      );
    case "Final":
      return (
        <span className="inline-flex items-center rounded-full bg-amber-400/10 px-2 py-0.5 text-[11px] font-medium text-amber-200/90">
          번역 완료
        </span>
      );
  }
}

interface TranscriptRowProps {
  row: CaptionRowDto;
  fontSize: number;
  onQuickGlossaryAdd?: (wrong: string, correct: string) => Promise<void> | void;
}

const TranscriptRowItem = memo(function TranscriptRowItem({
  row,
  fontSize,
  onQuickGlossaryAdd,
}: TranscriptRowProps) {
  const isSourcePartial = row.sourceState === "Partial";
  const isTargetPartial =
    row.translationState === "Partial" || row.translationState === "Pending";

  const hasTargetText = Boolean(row.targetText?.trim());
  const targetDisplay =
    row.translationState === "Pending"
      ? row.targetText?.trim() || "번역 중..."
      : row.translationState === "NotProvided"
        ? row.targetText?.trim() || "—"
        : row.targetText ?? "";

  return (
    <article
      data-sentence-id={row.sentenceId}
      className="grid grid-cols-2 border-b border-slate-400/10 transition-colors hover:bg-slate-800/30"
    >
      <div className="px-5 py-3.5">
        <div className="mb-1.5 flex flex-wrap items-center gap-2 text-xs text-slate-400">
          <span className="font-mono font-semibold text-slate-300 tabular-nums">
            #{row.sentenceId}
          </span>
          <span className="tabular-nums text-slate-500">{row.timestamp}</span>
          {row.sourceLanguage && (
            <span className="rounded bg-slate-800 px-1.5 py-0.5 text-[10px] font-medium uppercase text-slate-300">
              {row.sourceLanguage}
            </span>
          )}
          {sourceStateBadge(row.sourceState)}
        </div>
        <p
          style={{ fontSize: `${fontSize}px`, lineHeight: 1.55 }}
          className={`m-0 break-words whitespace-pre-wrap ${
            isSourcePartial
              ? "italic text-slate-300/85"
              : row.sourceState === "Interrupted"
                ? "text-slate-200/80"
                : "text-[#F1F5F9]"
          }`}
        >
          <EditableCaptionText
            text={row.sourceText}
            onCommitWord={onQuickGlossaryAdd}
          />
        </p>
      </div>

      <div className="border-l border-slate-400/10 px-5 py-3.5">
        <div className="mb-1.5 flex flex-wrap items-center gap-2 text-xs text-slate-400">
          {row.engineName && (
            <span className="rounded bg-slate-800/80 px-1.5 py-0.5 text-[11px] font-medium text-slate-300">
              {row.engineName}
            </span>
          )}
          {translationStateBadge(row.translationState)}
        </div>
        <p
          style={{ fontSize: `${fontSize}px`, lineHeight: 1.55 }}
          className={`m-0 break-words whitespace-pre-wrap ${
            row.translationState === "NotProvided"
              ? "text-slate-500"
              : isTargetPartial
                ? "italic text-[#FDE047]/75"
                : row.translationState === "Interrupted"
                  ? "text-[#FDE047]/75"
                  : "text-[#FDE047]"
          }`}
        >
          <EditableCaptionText
            text={targetDisplay}
            disabled={!hasTargetText}
            onCommitWord={onQuickGlossaryAdd}
          />
        </p>
      </div>
    </article>
  );
});

export function TranscriptPane({
  rows,
  captionFontSize,
  sourceLanguageHint,
  targetLanguage,
  isViewingLoadedMinutes,
  viewportRef,
  contentRef,
  showLatestButton,
  onJumpToLatest,
  onChangeLanguages,
  onQuickGlossaryAdd,
}: TranscriptPaneProps) {
  const localViewportRef = useRef<HTMLDivElement | null>(null);
  const effectiveViewportRef = viewportRef ?? localViewportRef;

  return (
    <section className="relative flex min-h-0 flex-1 flex-col bg-[#090D16]">
      <div className="grid shrink-0 grid-cols-2 border-b border-slate-400/15 bg-[#111827]">
        <div className="flex items-center justify-between gap-3 px-5 py-2.5">
          <div className="flex items-center gap-2">
            <span className="h-2 w-2 rounded-full bg-slate-300" />
            <span className="text-xs font-semibold tracking-wider text-slate-300">
              원문 · SOURCE
            </span>
          </div>
          <select
            aria-label="원문 언어 힌트"
            value={sourceLanguageHint}
            onChange={(e) => onChangeLanguages(e.target.value, targetLanguage)}
            className="rounded-md border border-slate-400/15 bg-[#161F30] px-2.5 py-1 text-xs font-medium text-slate-100 outline-none hover:border-slate-400/30 cursor-pointer"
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
        </div>

        <div className="flex items-center justify-between gap-3 border-l border-slate-400/15 px-5 py-2.5">
          <div className="flex items-center gap-2">
            <span className="h-2 w-2 rounded-full bg-[#FDE047]" />
            <span className="text-xs font-semibold tracking-wider text-slate-300">
              번역 · TARGET
            </span>
          </div>
          <select
            aria-label="번역 대상 언어"
            value={targetLanguage}
            onChange={(e) => onChangeLanguages(sourceLanguageHint, e.target.value)}
            className="rounded-md border border-slate-400/15 bg-[#161F30] px-2.5 py-1 text-xs font-medium text-slate-100 outline-none hover:border-slate-400/30 cursor-pointer"
          >
            {TARGET_LANGUAGE_OPTIONS.map((opt) => (
              <option key={opt.code} value={opt.code} className="bg-[#111827]">
                {opt.name}
              </option>
            ))}
          </select>
        </div>
      </div>

      {isViewingLoadedMinutes && (
        <div className="flex shrink-0 items-center gap-2 border-b border-amber-400/20 bg-amber-500/10 px-5 py-1.5 text-xs text-amber-200">
          <BookOpenCheck className="h-3.5 w-3.5 shrink-0" />
          <span>
            저장된 회의록 열람 모드입니다. 새 실시간 통역을 시작하려면 상단의 [통역 시작]을 누르세요.
          </span>
        </div>
      )}

      <div
        ref={effectiveViewportRef}
        tabIndex={0}
        aria-label="실시간 자막 피드"
        className="ali-scroll min-h-0 flex-1 overflow-y-auto outline-none"
        style={{ scrollBehavior: "auto" }}
      >
        <div ref={contentRef}>
          {rows.length === 0 ? (
            <div className="mx-auto my-8 max-w-2xl px-6">
              <div className="rounded-2xl border border-slate-400/15 bg-[#111827] p-6 shadow-2xl">
                <div className="mb-3 inline-flex items-center gap-2 rounded-full border border-emerald-500/30 bg-emerald-500/10 px-3 py-1 text-xs font-semibold text-emerald-300">
                  <Headphones className="h-3.5 w-3.5" />
                  <span>Teams 회의 통역 시작 가이드</span>
                </div>
                <h2 className="m-0 text-lg font-semibold text-slate-100">
                  Teams 회의를 실시간으로 통역하려면
                </h2>
                <ol className="mt-3 space-y-2 pl-5 text-sm leading-relaxed text-slate-300">
                  <li>Teams에서 설정 &gt; 장치 &gt; 오디오 설정을 엽니다.</li>
                  <li>
                    스피커를{" "}
                    <strong className="font-semibold text-cyan-300">
                      CABLE Input(VB-Audio Virtual Cable)
                    </strong>
                    으로 바꿉니다. (&apos;CABLE In 16ch&apos;가 아닙니다)
                  </li>
                  <li>마이크는 평소 사용하던 장치 그대로 둡니다.</li>
                  <li>
                    상단의 <strong className="text-emerald-300">[통역 시작]</strong>을 누릅니다. 회의 소리도 함께 들으려면 출력을{" "}
                    <strong className="text-slate-100">[둘 다]</strong>로 선택하세요.
                  </li>
                </ol>

                <div className="mt-4 overflow-hidden rounded-xl border border-slate-400/15 bg-[#090D16]">
                  <img
                    src="./assets/teams-speaker.png"
                    alt="Teams 스피커 설정 예시 화면"
                    className="block w-full max-w-[540px] object-contain"
                  />
                </div>

                <p className="mt-4 mb-0 text-xs leading-relaxed text-slate-400">
                  회의가 끝나면 Teams 스피커를 원래 장치로 되돌리세요. 그대로 두면 이 앱을 껐을 때 Teams 소리가 들리지 않습니다. 유튜브 같은 다른 PC 소리는 앱 시작 시 오디오 설정 안내에서 [전환하기]를 누르면 통역됩니다.
                </p>
              </div>
            </div>
          ) : (
            <div className="flex flex-col">
              {rows.map((row) => (
                <TranscriptRowItem
                  key={row.sentenceId}
                  row={row}
                  fontSize={captionFontSize}
                  onQuickGlossaryAdd={onQuickGlossaryAdd}
                />
              ))}
            </div>
          )}
        </div>
      </div>

      {showLatestButton && (
        <button
          type="button"
          onClick={onJumpToLatest}
          className="absolute right-6 bottom-4 z-20 inline-flex items-center gap-1.5 rounded-full border border-cyan-400/40 bg-[#161F30]/95 px-4 py-2 text-xs font-semibold text-cyan-200 shadow-xl transition-transform hover:scale-[1.02] hover:bg-cyan-500/20 cursor-pointer"
        >
          <span>최신 자막으로 ↓</span>
        </button>
      )}
    </section>
  );
}
