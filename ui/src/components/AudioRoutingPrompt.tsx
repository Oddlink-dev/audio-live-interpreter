import { Download, Volume2, X } from "lucide-react";
import type { CablePromptDto } from "../types/ali";

export interface AudioRoutingPromptProps {
  prompt: CablePromptDto | null;
  onRespondRouting: (accept: boolean) => void;
  onOpenDownload: () => void;
  onDismiss: () => void;
}

export function AudioRoutingPrompt({
  prompt,
  onRespondRouting,
  onOpenDownload,
  onDismiss,
}: AudioRoutingPromptProps) {
  if (!prompt || prompt.kind === "none") return null;

  const isSwitch = prompt.kind === "offer_switch";

  return (
    <div
      role="dialog"
      aria-modal="true"
      aria-label={isSwitch ? "오디오 라우팅 전환 안내" : "VB-CABLE 설치 안내"}
      className="fixed inset-0 z-50 flex items-center justify-center bg-black/70 p-4 backdrop-blur-[2px]"
    >
      <div className="w-full max-w-md rounded-2xl border border-slate-400/20 bg-[#111827] p-6 text-slate-100 shadow-2xl">
        <div className="flex items-start justify-between gap-3">
          <div className="flex items-center gap-2.5">
            <div className="flex h-9 w-9 items-center justify-center rounded-xl bg-cyan-500/15 text-cyan-300">
              {isSwitch ? (
                <Volume2 className="h-5 w-5" />
              ) : (
                <Download className="h-5 w-5" />
              )}
            </div>
            <h2 className="m-0 text-base font-semibold text-slate-100">
              {isSwitch
                ? "Windows 기본 출력을 전환할까요?"
                : "가상 오디오 장치(VB-CABLE)가 필요합니다"}
            </h2>
          </div>
          <button
            type="button"
            aria-label="안내 닫기"
            onClick={onDismiss}
            className="rounded-lg p-1 text-slate-400 hover:bg-slate-800 hover:text-white cursor-pointer"
          >
            <X className="h-4 w-4" />
          </button>
        </div>

        <div className="mt-4 space-y-2 text-sm leading-relaxed text-slate-300">
          {isSwitch ? (
            <>
              <p className="m-0">
                Windows 기본 오디오 출력을{" "}
                <strong className="text-cyan-300">
                  {prompt.cableName ?? "CABLE Input"}
                </strong>
                으로 바꾸면 YouTube, 브라우저, 회의 등 PC 소리를 자동으로 통역할 수 있습니다.
              </p>
              <p className="m-0 text-xs text-slate-400">
                앱을 종료하면 원래 사용하던 기본 스피커로 자동 복원됩니다.
              </p>
            </>
          ) : (
            <>
              <p className="m-0">
                PC 시스템 오디오를 캡처하기 위한 가상 오디오 케이블(VB-CABLE)이 감지되지 않았습니다.
              </p>
              <p className="m-0 text-xs text-slate-400">
                공식 다운로드 페이지(vb-audio.com/Cable)를 열어 설치한 뒤 앱을 다시 실행하세요.
              </p>
            </>
          )}
        </div>

        <div className="mt-6 flex items-center justify-end gap-2">
          {isSwitch ? (
            <>
              <button
                type="button"
                onClick={() => onRespondRouting(false)}
                className="rounded-lg border border-slate-400/20 px-4 py-2 text-xs font-medium text-slate-300 hover:bg-slate-800 cursor-pointer"
              >
                유지
              </button>
              <button
                type="button"
                onClick={() => onRespondRouting(true)}
                className="rounded-lg bg-cyan-500 px-4 py-2 text-xs font-semibold text-slate-950 hover:bg-cyan-400 cursor-pointer"
              >
                전환하기
              </button>
            </>
          ) : (
            <>
              <button
                type="button"
                onClick={onDismiss}
                className="rounded-lg border border-slate-400/20 px-4 py-2 text-xs font-medium text-slate-300 hover:bg-slate-800 cursor-pointer"
              >
                닫기
              </button>
              <button
                type="button"
                onClick={onOpenDownload}
                className="rounded-lg bg-cyan-500 px-4 py-2 text-xs font-semibold text-slate-950 hover:bg-cyan-400 cursor-pointer"
              >
                다운로드 페이지 열기
              </button>
            </>
          )}
        </div>
      </div>
    </div>
  );
}
