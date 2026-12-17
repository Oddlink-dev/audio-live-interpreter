import { render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { StatusFooter, formatRecordingDuration } from "../StatusFooter";
import type { TelemetryDto } from "../../types/ali";

function makeTelemetry(overrides: Partial<TelemetryDto> = {}): TelemetryDto {
  return {
    running: true,
    mode: "CaptionOnly",
    captureActive: true,
    playbackActive: false,
    engineActive: true,
    inputPeak: 0.25,
    captureName: "Mic",
    renderName: null,
    engineId: "fake",
    engineName: "Fake",
    engineStatus: "Running",
    sentBytes: 2048,
    droppedChunks: 0,
    playbackOverflows: 0,
    queueLength: 0,
    queueCapacity: 300,
    lastFinalLatencyMs: 120,
    transmitStatusText: "로컬 · 외부 전송 안 함",
    recording: false,
    recordingElapsedSec: 0,
    ...overrides,
  };
}

describe("StatusFooter", () => {
  it("formats recording durations as MM:SS below 1 hour and HH:MM:SS at or above 1 hour", () => {
    expect(formatRecordingDuration(0)).toBe("00:00");
    expect(formatRecordingDuration(65)).toBe("01:05");
    expect(formatRecordingDuration(3599)).toBe("59:59");
    expect(formatRecordingDuration(3600)).toBe("01:00:00");
    expect(formatRecordingDuration(3661)).toBe("01:01:01");
  });

  it("shows recording timer badge only while recording is active", () => {
    const { rerender } = render(
      <StatusFooter
        telemetry={makeTelemetry({ recording: false, recordingElapsedSec: 12 })}
        transmitStatusText="로컬 · 외부 전송 안 함"
        notice={null}
        onDismissNotice={vi.fn()}
      />,
    );

    expect(screen.queryByText(/녹음 \d{2}:\d{2}/)).not.toBeInTheDocument();

    rerender(
      <StatusFooter
        telemetry={makeTelemetry({ recording: true, recordingElapsedSec: 65 })}
        transmitStatusText="로컬 · 외부 전송 안 함"
        notice={null}
        onDismissNotice={vi.fn()}
      />,
    );
    expect(screen.getByText("녹음 01:05")).toBeInTheDocument();

    rerender(
      <StatusFooter
        telemetry={makeTelemetry({ recording: true, recordingElapsedSec: 3661 })}
        transmitStatusText="로컬 · 외부 전송 안 함"
        notice={null}
        onDismissNotice={vi.fn()}
      />,
    );
    expect(screen.getByText("녹음 01:01:01")).toBeInTheDocument();
  });

  it("shows passthrough status when audio capture is active while session is stopped", () => {
    render(
      <StatusFooter
        telemetry={makeTelemetry({
          running: false,
          mode: "Both",
          captureActive: true,
          playbackActive: true,
          engineActive: false,
          engineName: null,
          engineStatus: "Stopped",
          renderName: "Speakers",
          inputPeak: 0.35,
        })}
        transmitStatusText="로컬 · 외부 전송 안 함"
        notice={null}
        onDismissNotice={vi.fn()}
      />,
    );

    expect(screen.getByText("오디오: 패스스루 (신호 있음)")).toBeInTheDocument();
    expect(screen.getByText("재생: 켜짐 (Speakers)")).toBeInTheDocument();
  });
});
