import { AlertCircle, ShieldAlert, ShieldCheck, Volume2, X } from "lucide-react";
import type { EngineStatus, TelemetryDto } from "../types/ali";

export interface StatusFooterProps {
  telemetry: TelemetryDto | null;
  transmitStatusText: string;
  notice: string | null;
  onDismissNotice: () => void;
}

const SIGNAL_THRESHOLD = 0.01;

function formatEngineStatus(status: EngineStatus): string {
  switch (status) {
    case "Stopped":
      return "중지";
    case "Connecting":
      return "연결 중";
    case "Running":
      return "실행 중";
    case "Reconnecting":
      return "재연결 중";
    case "Faulted":
      return "오류";
  }
}

function formatLatency(ms: number | null): string {
  if (ms === null || !Number.isFinite(ms)) return "미측정";
  return `${(ms / 1000).toFixed(1)}초`;
}

export function formatRecordingDuration(totalSeconds: number): string {
  const safe = Number.isFinite(totalSeconds) ? Math.max(0, Math.floor(totalSeconds)) : 0;
  const hours = Math.floor(safe / 3600);
  const minutes = Math.floor((safe % 3600) / 60);
  const seconds = safe % 60;
  const mm = String(minutes).padStart(2, "0");
  const ss = String(seconds).padStart(2, "0");
  if (hours > 0) {
    const hh = String(hours).padStart(2, "0");
    return `${hh}:${mm}:${ss}`;
  }
  return `${mm}:${ss}`;
}

function isPrivateOrLocalTransmission(text: string): boolean {
  const lower = text.toLowerCase();
  return (
    lower.includes("로컬") ||
    lower.includes("사설") ||
    lower.includes("전송 안 함") ||
    lower.includes("미리보기") ||
    lower.includes("tailscale") ||
    lower.includes("127.") ||
    lower.includes("localhost")
  );
}

export function StatusFooter({
  telemetry,
  transmitStatusText,
  notice,
  onDismissNotice,
}: StatusFooterProps) {
  const running = telemetry?.running ?? false;
  const captureActive = telemetry?.captureActive ?? false;
  const audioMonitoring = running || captureActive;
  const peak = audioMonitoring
    ? Math.max(0, Math.min(1, telemetry?.inputPeak ?? 0))
    : 0;

  const audioLabel = !running
    ? captureActive
      ? peak >= SIGNAL_THRESHOLD
        ? "오디오: 패스스루 (신호 있음)"
        : "오디오: 패스스루 (무음)"
      : "오디오: 중지"
    : !captureActive
      ? "오디오: 장치 없음"
      : peak >= SIGNAL_THRESHOLD
        ? "오디오: 신호 있음"
        : "오디오: 무음";

  const playbackLabel = telemetry?.playbackActive
    ? `재생: 켜짐 (${telemetry.renderName ?? "기본 장치"})`
    : "재생: 꺼짐";

  const engineStatusText = formatEngineStatus(telemetry?.engineStatus ?? "Stopped");
  const sentKb = Math.floor((telemetry?.sentBytes ?? 0) / 1024);
  const engineLabel = telemetry?.engineName
    ? `엔진: ${engineStatusText} (${telemetry.engineName}) · ${sentKb} KB`
    : `엔진: ${engineStatusText}`;

  const dropped = telemetry?.droppedChunks ?? 0;
  const overflows = telemetry?.playbackOverflows ?? 0;
  const queueLength = telemetry?.queueLength ?? 0;
  const queueCapacity = telemetry?.queueCapacity ?? 300;
  const hasDropWarning = dropped > 0 || overflows > 0;

  const effectiveTransmit = telemetry?.transmitStatusText || transmitStatusText;
  const isSafeLocal = isPrivateOrLocalTransmission(effectiveTransmit);

  return (
    <footer className="shrink-0 border-t border-slate-400/15 bg-[#0B111E]">
      {notice && (
        <div
          role="status"
          className="flex items-center justify-between gap-3 border-b border-amber-400/20 bg-amber-500/10 px-4 py-1.5 text-xs text-amber-100"
        >
          <div className="flex min-w-0 items-center gap-2">
            <AlertCircle className="h-3.5 w-3.5 shrink-0 text-amber-300" />
            <span className="truncate" title={notice}>
              {notice}
            </span>
          </div>
          <button
            type="button"
            aria-label="알림 닫기"
            onClick={onDismissNotice}
            className="rounded p-0.5 text-amber-200/80 hover:bg-amber-400/20 hover:text-white cursor-pointer"
          >
            <X className="h-3.5 w-3.5" />
          </button>
        </div>
      )}

      <div className="flex flex-wrap items-center justify-between gap-x-4 gap-y-1.5 px-4 py-2 text-xs text-slate-300">
        <div className="flex flex-wrap items-center gap-x-4 gap-y-1">
          <div className="flex items-center gap-2">
            <Volume2
              className={`h-3.5 w-3.5 ${
                audioMonitoring && peak >= SIGNAL_THRESHOLD
                  ? "text-emerald-400"
                  : "text-slate-500"
              }`}
            />
            <span>{audioLabel}</span>
            <div
              aria-label="오디오 입력 피크 레벨"
              className="h-2 w-20 overflow-hidden rounded-full bg-slate-800"
            >
              <div
                className="h-full rounded-full bg-gradient-to-r from-emerald-400 via-cyan-400 to-amber-300 transition-[width] duration-75"
                style={{ width: `${Math.round(peak * 100)}%` }}
              />
            </div>
          </div>

          <span className="text-slate-400">{playbackLabel}</span>
          <span className="tabular-nums text-slate-200">{engineLabel}</span>
          <span className="tabular-nums text-slate-400">
            지연: {formatLatency(telemetry?.lastFinalLatencyMs ?? null)}
          </span>
          <span
            className={`tabular-nums ${
              hasDropWarning ? "font-semibold text-amber-300" : "text-slate-400"
            }`}
          >
            큐 {queueLength}/{queueCapacity} · 누락 {dropped} · 오버플로우{" "}
            {overflows}
          </span>
          {telemetry?.recording && (
            <span
              aria-label={`녹음 중 ${formatRecordingDuration(telemetry.recordingElapsedSec)}`}
              className="inline-flex items-center gap-1.5 rounded-full border border-rose-500/40 bg-rose-500/15 px-2 py-0.5 text-[11px] font-medium text-rose-200 tabular-nums"
            >
              <span className="relative flex h-2 w-2" aria-hidden="true">
                <span className="absolute inline-flex h-full w-full animate-ping rounded-full bg-rose-400 opacity-75" />
                <span className="relative inline-flex h-2 w-2 rounded-full bg-rose-500" />
              </span>
              <span>
                녹음 {formatRecordingDuration(telemetry.recordingElapsedSec)}
              </span>
            </span>
          )}
        </div>

        <div
          className={`inline-flex items-center gap-1.5 rounded-full border px-2.5 py-0.5 text-[11px] font-medium ${
            isSafeLocal
              ? "border-emerald-500/30 bg-emerald-500/10 text-emerald-300"
              : "border-amber-500/35 bg-amber-500/10 text-amber-200"
          }`}
        >
          {isSafeLocal ? (
            <ShieldCheck className="h-3.5 w-3.5 shrink-0" />
          ) : (
            <ShieldAlert className="h-3.5 w-3.5 shrink-0" />
          )}
          <span>{effectiveTransmit}</span>
        </div>
      </div>
    </footer>
  );
}
