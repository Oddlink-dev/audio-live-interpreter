import { AlertTriangle, X } from "lucide-react";
import type { ManualSaveCheckDto } from "../types/ali";

export interface OverwriteConfirmModalProps {
  pendingSave: ManualSaveCheckDto | null;
  confirming: boolean;
  onConfirm: (selectedPath: string) => void;
  onCancel: () => void;
}

export function OverwriteConfirmModal({
  pendingSave,
  confirming,
  onConfirm,
  onCancel,
}: OverwriteConfirmModalProps) {
  if (!pendingSave || !pendingSave.selectedPath) return null;

  return (
    <div
      role="dialog"
      aria-modal="true"
      aria-label="회의록 덮어쓰기 확인"
      className="fixed inset-0 z-50 flex items-center justify-center bg-black/70 p-4 backdrop-blur-[2px]"
    >
      <div className="w-full max-w-lg rounded-2xl border border-amber-400/25 bg-[#111827] p-6 text-slate-100 shadow-2xl">
        <div className="flex items-start justify-between gap-3">
          <div className="flex items-center gap-2.5">
            <div className="flex h-9 w-9 items-center justify-center rounded-xl bg-amber-500/15 text-amber-300">
              <AlertTriangle className="h-5 w-5" />
            </div>
            <div>
              <h2 className="m-0 text-base font-semibold text-slate-100">
                기존 회의록 파일을 덮어쓸까요?
              </h2>
              <p className="mt-0.5 mb-0 text-xs text-slate-400">
                원문·번역(이중언어) 쌍 파일이 이미 존재합니다.
              </p>
            </div>
          </div>
          <button
            type="button"
            aria-label="덮어쓰기 취소"
            onClick={onCancel}
            className="rounded-lg p-1 text-slate-400 hover:bg-slate-800 hover:text-white cursor-pointer"
          >
            <X className="h-4 w-4" />
          </button>
        </div>

        <div className="mt-4 space-y-2">
          <p className="m-0 text-xs font-medium text-slate-300">
            덮어쓰기 대상 파일:
          </p>
          <ul className="m-0 max-h-40 space-y-1 overflow-y-auto rounded-lg border border-slate-400/15 bg-[#090D16] p-3 text-xs text-amber-200 list-none">
            {pendingSave.existingPaths.map((filePath) => (
              <li key={filePath} className="font-mono break-all">
                {filePath}
              </li>
            ))}
          </ul>
          {pendingSave.primaryPath && pendingSave.secondaryPath && (
            <p className="m-0 text-[11px] text-slate-400">
              저장 쌍: {pendingSave.primaryPath} / {pendingSave.secondaryPath}
            </p>
          )}
        </div>

        <div className="mt-6 flex items-center justify-end gap-2">
          <button
            type="button"
            disabled={confirming}
            onClick={onCancel}
            className="rounded-lg border border-slate-400/20 px-4 py-2 text-xs font-medium text-slate-300 hover:bg-slate-800 disabled:opacity-50 cursor-pointer"
          >
            취소
          </button>
          <button
            type="button"
            disabled={confirming}
            onClick={() => onConfirm(pendingSave.selectedPath!)}
            className="rounded-lg bg-amber-400 px-4 py-2 text-xs font-semibold text-slate-950 hover:bg-amber-300 disabled:opacity-50 cursor-pointer"
          >
            {confirming ? "저장 중..." : "덮어쓰기"}
          </button>
        </div>
      </div>
    </div>
  );
}
