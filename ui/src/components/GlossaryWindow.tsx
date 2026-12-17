import { useEffect, useRef, useState, type FormEvent } from "react";
import { ArrowRight, BookMarked, Plus, Sparkles, Trash2 } from "lucide-react";
import { tauriClient } from "../api/tauriClient";
import {
  MAX_GLOSSARY_ITEMS,
  MAX_GLOSSARY_TEXT_LEN,
  type GlossaryEntry,
  type SettingsDto,
} from "../types/ali";

export interface GlossaryWindowProps {
  settings: SettingsDto;
  onSettingsUpdated: (next: SettingsDto) => void;
}

function parseHintsText(raw: string): string[] {
  const seen = new Set<string>();
  const out: string[] = [];
  for (const part of raw.split(/[\r\n,]+/)) {
    const trimmed = part.trim();
    if (!trimmed) continue;
    const key = trimmed.toLowerCase();
    if (seen.has(key)) continue;
    seen.add(key);
    out.push(trimmed);
  }
  return out;
}

export function GlossaryWindow({
  settings,
  onSettingsUpdated,
}: GlossaryWindowProps) {
  const [wrongInput, setWrongInput] = useState("");
  const [correctInput, setCorrectInput] = useState("");
  const [hintsText, setHintsText] = useState(() =>
    settings.glossaryHints.join("\n"),
  );
  const [saving, setSaving] = useState(false);
  const [applying, setApplying] = useState(false);
  const [feedback, setFeedback] = useState<{
    kind: "ok" | "error";
    text: string;
  } | null>(null);

  const wrongInputRef = useRef<HTMLInputElement | null>(null);
  const hintsDirtyRef = useRef(false);

  useEffect(() => {
    if (!hintsDirtyRef.current) {
      setHintsText(settings.glossaryHints.join("\n"));
    }
  }, [settings.glossaryHints]);

  const persistGlossary = async (
    nextEntries: GlossaryEntry[],
    nextHints: string[],
    formatOkMessage: (saved: SettingsDto) => string,
  ): Promise<SettingsDto | null> => {
    setSaving(true);
    setFeedback(null);
    try {
      const res = await tauriClient.updateSettings({
        glossaryEntries: nextEntries,
        glossaryHints: nextHints,
      });
      if (!res.ok) {
        setFeedback({
          kind: "error",
          text: res.notice ?? "용어사전을 저장하지 못했습니다.",
        });
        return null;
      }
      const applied: SettingsDto = res.settings ?? {
        ...settings,
        glossaryEntries: nextEntries,
        glossaryHints: nextHints,
      };
      onSettingsUpdated(applied);
      setFeedback({ kind: "ok", text: formatOkMessage(applied) });
      return applied;
    } finally {
      setSaving(false);
    }
  };

  const handleAddEntry = async (e: FormEvent) => {
    e.preventDefault();
    if (saving) return;
    const wrong = wrongInput.trim();
    const correct = correctInput.trim();
    if (!wrong || !correct) {
      setFeedback({
        kind: "error",
        text: "틀린 표현과 바른 표현을 모두 입력하세요.",
      });
      return;
    }
    if (wrong === correct) {
      setFeedback({
        kind: "error",
        text: "틀린 표현과 바른 표현이 동일합니다.",
      });
      return;
    }

    const key = wrong.toLowerCase();
    const filtered = settings.glossaryEntries.filter(
      (item) => item.wrong.toLowerCase() !== key,
    );
    if (filtered.length >= MAX_GLOSSARY_ITEMS) {
      setFeedback({
        kind: "error",
        text: `교정 규칙은 최대 ${MAX_GLOSSARY_ITEMS}개까지 등록할 수 있습니다. 기존 항목을 삭제한 뒤 추가하세요.`,
      });
      return;
    }
    const nextEntries = [{ wrong, correct }, ...filtered];
    const saved = await persistGlossary(
      nextEntries,
      settings.glossaryHints,
      (applied) => {
        const stored = applied.glossaryEntries.find(
          (item) => item.wrong.toLowerCase() === key,
        );
        return stored
          ? `규칙 추가됨: "${stored.wrong}" → "${stored.correct}" (통역 중 즉시 적용)`
          : "용어사전이 업데이트되었습니다.";
      },
    );
    if (saved) {
      setWrongInput("");
      setCorrectInput("");
      wrongInputRef.current?.focus();
    }
  };

  const handleDeleteEntry = async (targetWrong: string) => {
    if (saving) return;
    const key = targetWrong.toLowerCase();
    const nextEntries = settings.glossaryEntries.filter(
      (item) => item.wrong.toLowerCase() !== key,
    );
    await persistGlossary(
      nextEntries,
      settings.glossaryHints,
      () => `규칙 삭제됨: "${targetWrong}"`,
    );
  };

  const handleSaveHints = async () => {
    if (saving) return;
    const parsed = parseHintsText(hintsText);
    const saved = await persistGlossary(
      settings.glossaryEntries,
      parsed,
      (applied) =>
        parsed.length > applied.glossaryHints.length
          ? `고유명사 힌트 ${applied.glossaryHints.length}개 저장됨 (최대 ${MAX_GLOSSARY_ITEMS}개 제한)`
          : `고유명사 힌트 ${applied.glossaryHints.length}개 저장됨`,
    );
    if (saved) {
      hintsDirtyRef.current = false;
      setHintsText(saved.glossaryHints.join("\n"));
    }
  };

  const handleApplyToCurrent = async () => {
    setApplying(true);
    setFeedback(null);
    try {
      const res = await tauriClient.applyGlossaryToCurrentCaptions();
      setFeedback({
        kind: res.ok ? "ok" : "error",
        text:
          res.notice ??
          (res.ok
            ? "현재 자막에 용어사전을 적용했습니다."
            : "현재 자막 교정에 실패했습니다."),
      });
    } finally {
      setApplying(false);
    }
  };

  return (
    <div className="flex h-screen w-screen flex-col overflow-hidden bg-[#090D16] text-slate-100">
      <header className="flex shrink-0 items-center justify-between gap-3 border-b border-slate-400/15 bg-[#0F1624] px-4 py-3">
        <div className="flex min-w-0 items-center gap-2.5">
          <span className="flex h-8 w-8 shrink-0 items-center justify-center rounded-lg border border-cyan-500/30 bg-cyan-500/15 text-cyan-300">
            <BookMarked className="h-4 w-4" />
          </span>
          <div className="min-w-0">
            <h1 className="m-0 text-sm font-semibold text-slate-100">
              용어사전 · 실시간 단어 교정
            </h1>
            <p className="m-0 text-[11px] text-slate-400">
              추가·삭제 시 통역 중에도 즉시 적용됩니다. 대본·자막바의 단어를 클릭 → 수정 → Enter로도 바로 등록됩니다.
            </p>
          </div>
        </div>

        <button
          type="button"
          disabled={applying || settings.glossaryEntries.length === 0}
          onClick={() => void handleApplyToCurrent()}
          title="이미 화면에 표시된 현재 회의 자막에도 교정 규칙을 일괄 적용"
          className="inline-flex shrink-0 items-center gap-1.5 rounded-lg border border-amber-400/35 bg-amber-500/15 px-3 py-1.5 text-xs font-semibold text-amber-200 hover:bg-amber-500/25 disabled:cursor-not-allowed disabled:opacity-40 cursor-pointer"
        >
          <Sparkles className="h-3.5 w-3.5" />
          <span>{applying ? "교정 중..." : "현재 자막 일괄 교정"}</span>
        </button>
      </header>

      {feedback && (
        <div
          role="status"
          className={`shrink-0 border-b px-4 py-2 text-xs ${
            feedback.kind === "ok"
              ? "border-emerald-500/25 bg-emerald-500/10 text-emerald-200"
              : "border-rose-500/30 bg-rose-500/15 text-rose-200"
          }`}
        >
          {feedback.text}
        </div>
      )}

      <main className="ali-scroll min-h-0 flex-1 space-y-4 overflow-y-auto p-4">
        {/* Section 1: Real-time Replacement Rules */}
        <section className="space-y-3 rounded-xl border border-slate-400/15 bg-[#111827] p-4">
          <div className="flex items-center justify-between gap-2">
            <h2 className="m-0 text-xs font-semibold tracking-wide text-slate-200">
              오인식 자동 교정 ({settings.glossaryEntries.length}개)
            </h2>
            <span className="text-[11px] text-slate-400">
              원문·번역·회의록에 즉시 반영
            </span>
          </div>

          <form
            onSubmit={(e) => void handleAddEntry(e)}
            className="flex flex-wrap items-center gap-2"
          >
            <input
              ref={wrongInputRef}
              aria-label="틀린 표현"
              type="text"
              maxLength={MAX_GLOSSARY_TEXT_LEN}
              value={wrongInput}
              onChange={(e) => setWrongInput(e.target.value)}
              placeholder="틀린 표현 (예: 실팩스)"
              className="min-w-[140px] flex-1 rounded-lg border border-slate-400/20 bg-[#090D16] px-3 py-1.5 text-xs text-slate-100 outline-none focus:border-cyan-400/60"
            />
            <ArrowRight className="h-3.5 w-3.5 shrink-0 text-slate-500" />
            <input
              aria-label="바른 표현"
              type="text"
              maxLength={MAX_GLOSSARY_TEXT_LEN}
              value={correctInput}
              onChange={(e) => setCorrectInput(e.target.value)}
              placeholder="바른 표현 (예: Silfex)"
              className="min-w-[140px] flex-1 rounded-lg border border-slate-400/20 bg-[#090D16] px-3 py-1.5 text-xs text-slate-100 outline-none focus:border-cyan-400/60"
            />
            <button
              type="submit"
              disabled={saving}
              className="inline-flex items-center gap-1 rounded-lg bg-emerald-500 px-3 py-1.5 text-xs font-semibold text-slate-950 hover:bg-emerald-400 disabled:opacity-50 cursor-pointer"
            >
              <Plus className="h-3.5 w-3.5" />
              <span>추가</span>
            </button>
          </form>

          {settings.glossaryEntries.length === 0 ? (
            <p className="m-0 rounded-lg border border-dashed border-slate-700/70 bg-[#090D16]/60 px-3 py-4 text-center text-xs text-slate-400">
              등록된 교정 규칙이 없습니다. 자주 틀리는 단어를 위에서 바로 추가해 보세요.
            </p>
          ) : (
            <ul
              aria-label="등록된 교정 규칙 목록"
              className="m-0 max-h-56 list-none space-y-1.5 overflow-y-auto p-0"
            >
              {settings.glossaryEntries.map((entry) => (
                <li
                  key={entry.wrong}
                  className="flex items-center justify-between gap-2 rounded-lg border border-slate-400/10 bg-[#090D16]/80 px-3 py-1.5 text-xs"
                >
                  <div className="flex min-w-0 items-center gap-2">
                    <span className="truncate text-rose-200/90 line-through decoration-rose-400/50">
                      {entry.wrong}
                    </span>
                    <ArrowRight className="h-3 w-3 shrink-0 text-slate-500" />
                    <span className="truncate font-semibold text-emerald-300">
                      {entry.correct}
                    </span>
                  </div>
                  <button
                    type="button"
                    aria-label={`${entry.wrong} 규칙 삭제`}
                    disabled={saving}
                    onClick={() => void handleDeleteEntry(entry.wrong)}
                    className="rounded p-1 text-slate-400 hover:bg-rose-500/20 hover:text-rose-200 disabled:opacity-40 cursor-pointer"
                  >
                    <Trash2 className="h-3.5 w-3.5" />
                  </button>
                </li>
              ))}
            </ul>
          )}
        </section>

        {/* Section 2: Domain / Proper Noun Hints */}
        <section className="space-y-2.5 rounded-xl border border-slate-400/15 bg-[#111827] p-4">
          <div className="flex items-center justify-between gap-2">
            <h2 className="m-0 text-xs font-semibold tracking-wide text-slate-200">
              고유명사 · 전문 용어 힌트 ({settings.glossaryHints.length}개)
            </h2>
            <button
              type="button"
              disabled={saving}
              onClick={() => void handleSaveHints()}
              className="rounded-lg bg-cyan-500/20 px-3 py-1 text-xs font-semibold text-cyan-200 hover:bg-cyan-500/30 disabled:opacity-50 cursor-pointer"
            >
              힌트 저장
            </button>
          </div>
          <p className="m-0 text-[11px] leading-relaxed text-slate-400">
            회사명·장비명·약어·인명을 줄바꿈 또는 쉼표(,)로 입력하면 Soniox 인식 힌트 및 Cohere Gemma 번역에 전달됩니다. 위 교정 규칙의{" "}
            <strong className="text-slate-200">바른 표현</strong>은 자동으로 함께 포함됩니다.
          </p>
          <textarea
            aria-label="고유명사 힌트 입력"
            rows={4}
            value={hintsText}
            onChange={(e) => {
              hintsDirtyRef.current = true;
              setHintsText(e.target.value);
            }}
            placeholder={"예:\nSilfex\nTGV\nXCIM\nR055"}
            className="w-full resize-y rounded-lg border border-slate-400/20 bg-[#090D16] px-3 py-2 font-mono text-xs text-slate-100 outline-none focus:border-cyan-400/60"
          />
        </section>
      </main>
    </div>
  );
}
