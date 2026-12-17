import { act, fireEvent, render, screen } from "@testing-library/react";
import { useRef, useState } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { TranscriptPane } from "../../components/TranscriptPane";
import { useAutoFollow } from "../useAutoFollow";
import type { CaptionRowDto } from "../../types/ali";

class MockResizeObserver {
  static instances: MockResizeObserver[] = [];
  private callback: ResizeObserverCallback;
  observedTargets: Element[] = [];

  constructor(callback: ResizeObserverCallback) {
    this.callback = callback;
    MockResizeObserver.instances.push(this);
  }

  observe(target: Element) {
    this.observedTargets.push(target);
  }

  unobserve(target: Element) {
    this.observedTargets = this.observedTargets.filter((t) => t !== target);
  }

  disconnect() {
    this.observedTargets = [];
  }

  trigger(target?: Element) {
    const first = target ?? this.observedTargets[0];
    if (!first) return;
    const entry = {
      target: first,
      contentRect: first.getBoundingClientRect(),
      borderBoxSize: [],
      contentBoxSize: [],
      devicePixelContentBoxSize: [],
    } as unknown as ResizeObserverEntry;
    this.callback([entry], this);
  }

  static triggerAll() {
    act(() => {
      for (const instance of MockResizeObserver.instances) {
        instance.trigger();
      }
    });
  }
}

function makeRows(count: number, prefix = "문장"): CaptionRowDto[] {
  return Array.from({ length: count }, (_, idx) => {
    const num = String(idx + 1).padStart(4, "0");
    return {
      sentenceId: num,
      sourceText: `${prefix} source ${idx + 1}`,
      sourceState: "Final",
      targetText: `${prefix} 번역 ${idx + 1}`,
      translationState: "Final",
      sourceLanguage: "en",
      engineName: "Fake",
      timestamp: `10:00:${String(idx % 60).padStart(2, "0")}`,
    };
  });
}

function AutoFollowHarness({ initialRows }: { initialRows: CaptionRowDto[] }) {
  const [rows, setRows] = useState<CaptionRowDto[]>(initialRows);
  const [revision, setRevision] = useState<number>(1);
  const viewportRef = useRef<HTMLDivElement | null>(null);
  const contentRef = useRef<HTMLDivElement | null>(null);

  const { isFollowing, hasOverflow, showLatestButton, jumpToLatest } =
    useAutoFollow({
      viewportRef,
      contentRef,
      deps: [rows, revision],
      initialFollowing: true,
    });

  return (
    <div>
      <div data-testid="follow-state">
        {isFollowing ? "following" : "paused"}:{hasOverflow ? "overflow" : "fit"}
      </div>
      <button
        type="button"
        onClick={() => {
          setRows((prev) => [
            ...prev,
            {
              sentenceId: String(prev.length + 1).padStart(4, "0"),
              sourceText: `Appended sentence ${prev.length + 1}`,
              sourceState: "Partial",
              targetText: `추가 번역 ${prev.length + 1}`,
              translationState: "Pending",
              sourceLanguage: "en",
              engineName: "Fake",
              timestamp: "10:05:00",
            },
          ]);
          setRevision((r) => r + 1);
        }}
      >
        append-row
      </button>
      <button
        type="button"
        onClick={() => {
          // Simulate i=10 merge (Replace reducing rows from 12 to 9)
          setRows(makeRows(9, "병합"));
          setRevision((r) => r + 1);
        }}
      >
        merge-i10
      </button>
      <button
        type="button"
        onClick={() => {
          // Simulate i=15 split (Replace changing rows)
          setRows(makeRows(11, "분할"));
          setRevision((r) => r + 1);
        }}
      >
        split-i15
      </button>
      <TranscriptPane
        rows={rows}
        captionFontSize={18}
        sourceLanguageHint=""
        targetLanguage="ko"
        isViewingLoadedMinutes={false}
        viewportRef={viewportRef}
        contentRef={contentRef}
        showLatestButton={showLatestButton}
        onJumpToLatest={jumpToLatest}
        onChangeLanguages={() => undefined}
      />
    </div>
  );
}

function attachScrollMetrics(
  el: HTMLElement,
  initial: { clientHeight: number; scrollHeight: number; scrollTop?: number },
) {
  const metrics = {
    clientHeight: initial.clientHeight,
    scrollHeight: initial.scrollHeight,
    scrollTop: initial.scrollTop ?? 0,
  };
  Object.defineProperty(el, "clientHeight", {
    configurable: true,
    get: () => metrics.clientHeight,
  });
  Object.defineProperty(el, "scrollHeight", {
    configurable: true,
    get: () => metrics.scrollHeight,
  });
  Object.defineProperty(el, "scrollTop", {
    configurable: true,
    get: () => metrics.scrollTop,
    set: (value: number) => {
      const maxTop = Math.max(0, metrics.scrollHeight - metrics.clientHeight);
      metrics.scrollTop = Math.max(0, Math.min(maxTop, value));
    },
  });
  return metrics;
}

describe("useAutoFollow", () => {
  const originalResizeObserver = globalThis.ResizeObserver;

  beforeEach(() => {
    MockResizeObserver.instances = [];
    globalThis.ResizeObserver =
      MockResizeObserver as unknown as typeof ResizeObserver;
  });

  afterEach(() => {
    globalThis.ResizeObserver = originalResizeObserver;
    vi.restoreAllMocks();
  });

  it("(a) tracks the bottom automatically when initial and appended rows overflow", () => {
    render(<AutoFollowHarness initialRows={makeRows(8)} />);
    const viewport = screen.getByLabelText("실시간 자막 피드");
    const metrics = attachScrollMetrics(viewport, {
      clientHeight: 300,
      scrollHeight: 620,
    });

    MockResizeObserver.triggerAll();
    expect(viewport.scrollTop).toBe(320);
    expect(screen.getByTestId("follow-state")).toHaveTextContent(
      "following:overflow",
    );
    expect(
      screen.queryByRole("button", { name: /최신 자막으로/ }),
    ).not.toBeInTheDocument();

    metrics.scrollHeight = 700;
    fireEvent.click(screen.getByText("append-row"));
    expect(viewport.scrollTop).toBe(400);
    expect(screen.getByTestId("follow-state")).toHaveTextContent(
      "following:overflow",
    );
  });

  it("(b) keeps auto-scroll pinned when partial caption wraps and grows content height via ResizeObserver", () => {
    render(<AutoFollowHarness initialRows={makeRows(8)} />);
    const viewport = screen.getByLabelText("실시간 자막 피드");
    const metrics = attachScrollMetrics(viewport, {
      clientHeight: 300,
      scrollHeight: 620,
    });

    MockResizeObserver.triggerAll();
    expect(viewport.scrollTop).toBe(320);

    // Partial caption wraps onto multiple lines -> content height increases without row count changing
    metrics.scrollHeight = 740;
    MockResizeObserver.triggerAll();

    expect(viewport.scrollTop).toBe(440);
    expect(screen.getByTestId("follow-state")).toHaveTextContent(
      "following:overflow",
    );
  });

  it("(c) keeps isFollowing active when i=10 merge and i=15 split shrink/replace content height", () => {
    render(<AutoFollowHarness initialRows={makeRows(12)} />);
    const viewport = screen.getByLabelText("실시간 자막 피드");
    const metrics = attachScrollMetrics(viewport, {
      clientHeight: 300,
      scrollHeight: 740,
    });

    MockResizeObserver.triggerAll();
    expect(viewport.scrollTop).toBe(440);

    // i=10 merge shrinks scrollHeight from 740 to 520
    metrics.scrollHeight = 520;
    metrics.scrollTop = 220; // browser clamps scrollTop on shrink
    fireEvent.click(screen.getByText("merge-i10"));
    fireEvent.scroll(viewport);
    MockResizeObserver.triggerAll();

    expect(viewport.scrollTop).toBe(220);
    expect(screen.getByTestId("follow-state")).toHaveTextContent(
      "following:overflow",
    );
    expect(
      screen.queryByRole("button", { name: /최신 자막으로/ }),
    ).not.toBeInTheDocument();

    // i=15 split updates rows and height to 640
    metrics.scrollHeight = 640;
    fireEvent.click(screen.getByText("split-i15"));
    MockResizeObserver.triggerAll();

    expect(viewport.scrollTop).toBe(340);
    expect(screen.getByTestId("follow-state")).toHaveTextContent(
      "following:overflow",
    );
  });

  it("(d) releases programmatic lock immediately on upward wheel input, pauses at >16px, and shows floating button", () => {
    render(<AutoFollowHarness initialRows={makeRows(10)} />);
    const viewport = screen.getByLabelText("실시간 자막 피드");
    const metrics = attachScrollMetrics(viewport, {
      clientHeight: 300,
      scrollHeight: 680,
    });

    // Trigger programmatic auto-scroll (programmaticLockRef becomes active immediately)
    metrics.scrollHeight = 760;
    fireEvent.click(screen.getByText("append-row"));
    expect(viewport.scrollTop).toBe(460);

    // Within the same tick (programmatic lock still active), user wheels up -> >16px away from bottom
    fireEvent.wheel(viewport, { deltaY: -120 });
    metrics.scrollTop = 400; // distance from bottom = 460 - 400 = 60 (> 16px)
    fireEvent.scroll(viewport);

    expect(screen.getByTestId("follow-state")).toHaveTextContent(
      "paused:overflow",
    );
    expect(
      screen.getByRole("button", { name: "최신 자막으로 ↓" }),
    ).toBeInTheDocument();

    // Subsequent new captions must NOT move user's scroll position while paused
    metrics.scrollHeight = 840;
    fireEvent.click(screen.getByText("append-row"));
    expect(viewport.scrollTop).toBe(400);
  });

  it("(e) automatically resumes following when user scrolls back within <=8px of bottom", () => {
    render(<AutoFollowHarness initialRows={makeRows(10)} />);
    const viewport = screen.getByLabelText("실시간 자막 피드");
    const metrics = attachScrollMetrics(viewport, {
      clientHeight: 300,
      scrollHeight: 760,
    });

    MockResizeObserver.triggerAll();
    expect(viewport.scrollTop).toBe(460);

    // Pause by wheeling up
    fireEvent.wheel(viewport, { deltaY: -100 });
    metrics.scrollTop = 200;
    fireEvent.scroll(viewport);
    expect(screen.getByTestId("follow-state")).toHaveTextContent(
      "paused:overflow",
    );

    // Scroll back within 6px (<= 8px) of bottom (maxScrollTop = 460, scrollTop = 454)
    metrics.scrollTop = 454;
    fireEvent.scroll(viewport);

    expect(screen.getByTestId("follow-state")).toHaveTextContent(
      "following:overflow",
    );
    expect(
      screen.queryByRole("button", { name: "최신 자막으로 ↓" }),
    ).not.toBeInTheDocument();

    // New row now tracks bottom again
    metrics.scrollHeight = 820;
    fireEvent.click(screen.getByText("append-row"));
    expect(viewport.scrollTop).toBe(520);
  });

  it("(f) resumes following and jumps to bottom when clicking '최신 자막으로 ↓'", () => {
    render(<AutoFollowHarness initialRows={makeRows(10)} />);
    const viewport = screen.getByLabelText("실시간 자막 피드");
    const metrics = attachScrollMetrics(viewport, {
      clientHeight: 300,
      scrollHeight: 820,
    });

    MockResizeObserver.triggerAll();
    expect(viewport.scrollTop).toBe(520);

    // Pause by scrolling up
    fireEvent.wheel(viewport, { deltaY: -120 });
    metrics.scrollTop = 120;
    fireEvent.scroll(viewport);

    const latestBtn = screen.getByRole("button", { name: "최신 자막으로 ↓" });
    expect(latestBtn).toBeInTheDocument();

    fireEvent.click(latestBtn);

    expect(viewport.scrollTop).toBe(520);
    expect(screen.getByTestId("follow-state")).toHaveTextContent(
      "following:overflow",
    );
    expect(
      screen.queryByRole("button", { name: "최신 자막으로 ↓" }),
    ).not.toBeInTheDocument();
  });
});
