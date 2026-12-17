import {
  useEffect,
  useMemo,
  useRef,
  useState,
  type KeyboardEvent as ReactKeyboardEvent,
  type MouseEvent as ReactMouseEvent,
} from "react";
import { MAX_GLOSSARY_TEXT_LEN } from "../types/ali";

// Rust glossary.rs(?-u:\b)와 정합되도록 '_'를 단어 문자로 포함하고 결합 발음 기호(\p{M})·곡선 아포스트로피(’)를 보존한다.
const WORD_TOKEN_RE =
  /([\p{L}\p{N}_][\p{L}\p{M}\p{N}_]*(?:[-'\u2019][\p{L}\p{M}\p{N}_]+)*)/gu;

export interface TextToken {
  text: string;
  isWord: boolean;
}

export function tokenizeCaptionWords(text: string): TextToken[] {
  if (!text) return [];
  const tokens: TextToken[] = [];
  let lastIndex = 0;
  WORD_TOKEN_RE.lastIndex = 0;
  let match: RegExpExecArray | null;
  while ((match = WORD_TOKEN_RE.exec(text)) !== null) {
    if (match.index > lastIndex) {
      tokens.push({
        text: text.slice(lastIndex, match.index),
        isWord: false,
      });
    }
    tokens.push({ text: match[0], isWord: true });
    lastIndex = match.index + match[0].length;
  }
  if (lastIndex < text.length) {
    tokens.push({ text: text.slice(lastIndex), isWord: false });
  }
  return tokens;
}

export interface EditableCaptionTextProps {
  text: string;
  disabled?: boolean;
  onCommitWord?: (wrong: string, correct: string) => Promise<void> | void;
}

interface EditingState {
  tokenIndex: number;
  original: string;
  draft: string;
}

export function EditableCaptionText({
  text,
  disabled = false,
  onCommitWord,
}: EditableCaptionTextProps) {
  const [editing, setEditing] = useState<EditingState | null>(null);
  const [submitting, setSubmitting] = useState(false);
  const inputRef = useRef<HTMLInputElement | null>(null);
  const submittingRef = useRef(false);
  const isComposingRef = useRef(false);
  const lastCompositionEndMsRef = useRef(0);

  const tokens = useMemo(() => tokenizeCaptionWords(text), [text]);

  // 실시간 Partial/Reset 업데이트나 disabled 전환으로 대상 토큰이 바뀌거나 사라지면 편집 상태를 안전하게 정리한다.
  useEffect(() => {
    if (!editing) return;
    if (disabled) {
      setEditing(null);
      return;
    }
    const target = tokens[editing.tokenIndex];
    if (!target || !target.isWord || target.text !== editing.original) {
      setEditing(null);
    }
  }, [disabled, editing, tokens]);

  useEffect(() => {
    if (editing && inputRef.current) {
      inputRef.current.focus();
      inputRef.current.select();
    }
  }, [editing?.tokenIndex, editing?.original]);

  if (disabled || !onCommitWord) {
    return <>{text}</>;
  }

  const handleWordClick = (
    event: ReactMouseEvent<HTMLSpanElement>,
    tokenIndex: number,
    word: string,
  ) => {
    if (submittingRef.current) return;
    // 사용자가 드래그로 복사 영역을 선택한 경우 인라인 편집을 열지 않는다.
    const selected = window.getSelection?.()?.toString() ?? "";
    if (selected.trim().length > 0) return;

    event.stopPropagation();
    const bounded = word.slice(0, MAX_GLOSSARY_TEXT_LEN);
    setEditing({
      tokenIndex,
      original: word,
      draft: bounded,
    });
  };

  const handleCancel = () => {
    if (submittingRef.current) return;
    setEditing(null);
  };

  const handleCommit = async () => {
    if (!editing || submittingRef.current) return;
    const wrong = editing.original.trim().slice(0, MAX_GLOSSARY_TEXT_LEN);
    const correct = editing.draft.trim().slice(0, MAX_GLOSSARY_TEXT_LEN);
    if (!wrong || !correct || wrong === correct) {
      setEditing(null);
      return;
    }
    submittingRef.current = true;
    setSubmitting(true);
    try {
      await onCommitWord(wrong, correct);
      setEditing(null);
    } catch {
      // 저장 실패 시 미처리 프로미스 거부를 막고 사용자 입력값을 보존한다.
    } finally {
      submittingRef.current = false;
      setSubmitting(false);
    }
  };

  const handleKeyDown = (event: ReactKeyboardEvent<HTMLInputElement>) => {
    // 인라인 입력 중 모든 키 입력(IME 229, Space, 화살표, Escape 등)이 상위 스크롤/단축키로 전파되지 않도록 차단한다.
    event.stopPropagation();

    const recentlyEndedComposition =
      Date.now() - lastCompositionEndMsRef.current < 40;
    if (
      isComposingRef.current ||
      event.nativeEvent.isComposing ||
      event.keyCode === 229 ||
      (event.key === "Enter" && recentlyEndedComposition)
    ) {
      return;
    }
    if (event.key === "Enter") {
      event.preventDefault();
      void handleCommit();
      return;
    }
    if (event.key === "Escape") {
      event.preventDefault();
      handleCancel();
    }
  };

  return (
    <>
      {tokens.map((token, idx) => {
        if (!token.isWord) {
          return <span key={idx}>{token.text}</span>;
        }
        if (
          editing &&
          editing.tokenIndex === idx &&
          token.text === editing.original
        ) {
          const charWidth = Math.min(Math.max(editing.draft.length + 2, 4), 32);
          return (
            <input
              key={idx}
              ref={inputRef}
              type="text"
              aria-label={`"${editing.original}" 단어 교정 입력`}
              title="수정 후 Enter로 용어사전 등록 · Esc 취소"
              spellCheck={false}
              maxLength={MAX_GLOSSARY_TEXT_LEN}
              disabled={submitting}
              value={editing.draft}
              onChange={(e) =>
                setEditing((prev) =>
                  prev ? { ...prev, draft: e.target.value } : null,
                )
              }
              onCompositionStart={() => {
                isComposingRef.current = true;
              }}
              onCompositionEnd={() => {
                isComposingRef.current = false;
                lastCompositionEndMsRef.current = Date.now();
              }}
              onKeyDown={handleKeyDown}
              onBlur={handleCancel}
              onClick={(e) => e.stopPropagation()}
              onMouseDown={(e) => e.stopPropagation()}
              style={{ width: `${charWidth}ch` }}
              className="mx-0.5 inline-block select-text rounded border border-cyan-400 bg-[#0F172A] px-1.5 py-0 font-sans text-[inherit] leading-[inherit] font-semibold text-white shadow-md outline-none ring-2 ring-cyan-400/40"
            />
          );
        }
        return (
          <span
            key={idx}
            data-editable-word="true"
            title="클릭하여 단어 교정 · Enter로 용어사전 등록"
            onClick={(e) => handleWordClick(e, idx, token.text)}
            className="cursor-text rounded px-0.5 -mx-0.5 transition-colors hover:bg-cyan-400/20 hover:underline hover:decoration-cyan-300/75 hover:decoration-dotted"
          >
            {token.text}
          </span>
        );
      })}
    </>
  );
}
