import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CaptionBarView } from "../../components/CaptionBarView";
import { DEFAULT_SETTINGS, type CaptionRowDto, type SettingsDto } from "../../types/ali";

// jsdom does not define PointerEvent; polyfill from MouseEvent so pointerId/button/screenY work identically to browsers.
if (typeof window !== "undefined" && typeof window.PointerEvent === "undefined") {
  class JsdomPointerEvent extends MouseEvent {
    readonly pointerId: number;
    constructor(type: string, params: PointerEventInit = {}) {
      super(type, params);
      this.pointerId = params.pointerId ?? 0;
    }
  }
  (window as unknown as { PointerEvent: typeof JsdomPointerEvent }).PointerEvent = JsdomPointerEvent;
}

const invokeMock = vi.fn();
const startResizeDraggingMock = vi.fn();

vi.mock("@tauri-apps/api/core", () => ({
  invoke: (...args: unknown[]) => invokeMock(...args),
}));

vi.mock("@tauri-apps/api/window", () => ({
  getCurrentWindow: () => ({
    label: "caption-bar",
    startResizeDragging: startResizeDraggingMock,
    isFullscreen: vi.fn().mockResolvedValue(false),
    setFullscreen: vi.fn().mockResolvedValue(undefined),
  }),
}));

const sampleRows: CaptionRowDto[] = [
  {
    sentenceId: "0001",
    sourceText: "Hello everyone, let's begin.",
    sourceState: "Final",
    targetText: "안녕하세요, 시작하겠습니다.",
    translationState: "Final",
    sourceLanguage: "en",
    engineName: "Fake",
    timestamp: "10:00:01",
  },
];

function renderBar(overrides: Partial<SettingsDto> = {}) {
  const settings: SettingsDto = { ...DEFAULT_SETTINGS, ...overrides };
  const onSettingsUpdated = vi.fn();
  const onToggleStartStop = vi.fn();
  const onChangeLanguages = vi.fn();

  const utils = render(
    <CaptionBarView
      rows={sampleRows}
      revision={1}
      settings={settings}
      isRunning={false}
      onToggleStartStop={onToggleStartStop}
      onChangeLanguages={onChangeLanguages}
      onSettingsUpdated={onSettingsUpdated}
    />,
  );

  return { ...utils, settings, onSettingsUpdated };
}

describe("CaptionBarView", () => {
  beforeEach(() => {
    invokeMock.mockReset();
    startResizeDraggingMock.mockReset();
    invokeMock.mockImplementation(async (cmd: string, payload?: Record<string, unknown>) => {
      if (cmd === "preview_caption_bar_height") {
        return payload?.height;
      }
      if (cmd === "set_caption_bar_height") {
        return {
          ok: true,
          notice: null,
          settings: { ...DEFAULT_SETTINGS, captionBarHeight: payload?.height },
        };
      }
      if (cmd === "update_settings") {
        const patch = (payload?.patch ?? {}) as Partial<SettingsDto>;
        return {
          ok: true,
          notice: null,
          settings: { ...DEFAULT_SETTINGS, ...patch },
        };
      }
      if (cmd === "set_caption_bar_pin") {
        return {
          ok: true,
          notice: null,
          settings: { ...DEFAULT_SETTINGS, alwaysOnTopBar: payload?.pinned },
        };
      }
      return { ok: true, notice: null };
    });

    (window as unknown as Record<string, unknown>).__TAURI_INTERNALS__ = {};
  });

  afterEach(() => {
    delete (window as unknown as Record<string, unknown>).__TAURI_INTERNALS__;
  });

  it("adjusts caption bar height in 16px steps clamped within 84..420px and invokes set_caption_bar_height", async () => {
    const { rerender, onSettingsUpdated } = renderBar({ captionBarHeight: 132 });

    fireEvent.click(screen.getByRole("button", { name: "바 높이 키우기" }));
    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("set_caption_bar_height", {
        height: 148,
      });
    });

    fireEvent.click(screen.getByRole("button", { name: "바 높이 줄이기" }));
    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("set_caption_bar_height", {
        height: 116,
      });
    });

    // Near minimum (92 - 16 = 76 -> clamped to 84)
    rerender(
      <CaptionBarView
        rows={sampleRows}
        revision={1}
        settings={{ ...DEFAULT_SETTINGS, captionBarHeight: 92 }}
        isRunning={false}
        onToggleStartStop={vi.fn()}
        onChangeLanguages={vi.fn()}
        onSettingsUpdated={onSettingsUpdated}
      />,
    );
    fireEvent.click(screen.getByRole("button", { name: "바 높이 줄이기" }));
    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("set_caption_bar_height", {
        height: 84,
      });
    });

    // At exact minimum 84, H− is disabled
    rerender(
      <CaptionBarView
        rows={sampleRows}
        revision={1}
        settings={{ ...DEFAULT_SETTINGS, captionBarHeight: 84 }}
        isRunning={false}
        onToggleStartStop={vi.fn()}
        onChangeLanguages={vi.fn()}
        onSettingsUpdated={onSettingsUpdated}
      />,
    );
    expect(screen.getByRole("button", { name: "바 높이 줄이기" })).toBeDisabled();

    // Near maximum (410 + 16 = 426 -> clamped to 420)
    rerender(
      <CaptionBarView
        rows={sampleRows}
        revision={1}
        settings={{ ...DEFAULT_SETTINGS, captionBarHeight: 410 }}
        isRunning={false}
        onToggleStartStop={vi.fn()}
        onChangeLanguages={vi.fn()}
        onSettingsUpdated={onSettingsUpdated}
      />,
    );
    fireEvent.click(screen.getByRole("button", { name: "바 높이 키우기" }));
    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("set_caption_bar_height", {
        height: 420,
      });
    });

    // At exact maximum 420, H+ is disabled
    rerender(
      <CaptionBarView
        rows={sampleRows}
        revision={1}
        settings={{ ...DEFAULT_SETTINGS, captionBarHeight: 420 }}
        isRunning={false}
        onToggleStartStop={vi.fn()}
        onChangeLanguages={vi.fn()}
        onSettingsUpdated={onSettingsUpdated}
      />,
    );
    expect(screen.getByRole("button", { name: "바 높이 키우기" })).toBeDisabled();
  });

  it("adjusts caption bar font size in 2px steps clamped within 12..40px and invokes update_settings", async () => {
    const { rerender, onSettingsUpdated } = renderBar({
      captionBarFontSize: 18,
    });

    expect(screen.getByText("안녕하세요, 시작하겠습니다.")).toHaveStyle({
      fontSize: "18px",
    });

    fireEvent.click(screen.getByRole("button", { name: "자막바 글자 키우기" }));
    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("update_settings", {
        patch: { captionBarFontSize: 20 },
      });
    });

    fireEvent.click(screen.getByRole("button", { name: "자막바 글자 줄이기" }));
    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("update_settings", {
        patch: { captionBarFontSize: 16 },
      });
    });

    // Clamped at lower bound (13 - 2 -> 12) and disabled at 12
    rerender(
      <CaptionBarView
        rows={sampleRows}
        revision={1}
        settings={{ ...DEFAULT_SETTINGS, captionBarFontSize: 13 }}
        isRunning={false}
        onToggleStartStop={vi.fn()}
        onChangeLanguages={vi.fn()}
        onSettingsUpdated={onSettingsUpdated}
      />,
    );
    fireEvent.click(screen.getByRole("button", { name: "자막바 글자 줄이기" }));
    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("update_settings", {
        patch: { captionBarFontSize: 12 },
      });
    });

    rerender(
      <CaptionBarView
        rows={sampleRows}
        revision={1}
        settings={{ ...DEFAULT_SETTINGS, captionBarFontSize: 12 }}
        isRunning={false}
        onToggleStartStop={vi.fn()}
        onChangeLanguages={vi.fn()}
        onSettingsUpdated={onSettingsUpdated}
      />,
    );
    expect(
      screen.getByRole("button", { name: "자막바 글자 줄이기" }),
    ).toBeDisabled();

    // Clamped at upper bound (39 + 2 -> 40) and disabled at 40
    rerender(
      <CaptionBarView
        rows={sampleRows}
        revision={1}
        settings={{ ...DEFAULT_SETTINGS, captionBarFontSize: 39 }}
        isRunning={false}
        onToggleStartStop={vi.fn()}
        onChangeLanguages={vi.fn()}
        onSettingsUpdated={onSettingsUpdated}
      />,
    );
    fireEvent.click(screen.getByRole("button", { name: "자막바 글자 키우기" }));
    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("update_settings", {
        patch: { captionBarFontSize: 40 },
      });
    });

    rerender(
      <CaptionBarView
        rows={sampleRows}
        revision={1}
        settings={{ ...DEFAULT_SETTINGS, captionBarFontSize: 40 }}
        isRunning={false}
        onToggleStartStop={vi.fn()}
        onChangeLanguages={vi.fn()}
        onSettingsUpdated={onSettingsUpdated}
      />,
    );
    expect(
      screen.getByRole("button", { name: "자막바 글자 키우기" }),
    ).toBeDisabled();
  });

  it("toggles pin state via set_caption_bar_pin and exits to main window via exit_caption_bar", async () => {
    renderBar({ alwaysOnTopBar: true });

    const pinButton = screen.getByRole("button", { name: "항상 위 고정" });
    expect(pinButton).toHaveAttribute("aria-pressed", "true");
    fireEvent.click(pinButton);

    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("set_caption_bar_pin", {
        pinned: false,
      });
    });

    fireEvent.click(screen.getByRole("button", { name: "전체 창" }));
    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("exit_caption_bar");
    });

    fireEvent.click(screen.getByRole("button", { name: "용어사전" }));
    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("open_glossary_window");
    });
  });

  it("resizes caption bar height smoothly by dragging the top handle upward and commits on pointerup", async () => {
    const { onSettingsUpdated } = renderBar({ captionBarHeight: 132 });

    const handle = screen.getByRole("separator", {
      name: "자막바 상단 높이 조절 핸들",
    });

    fireEvent.pointerDown(handle, { pointerId: 1, button: 0, screenY: 900 });
    fireEvent.pointerMove(handle, { pointerId: 1, button: 0, screenY: 820 });

    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("preview_caption_bar_height", {
        height: 212,
      });
    });
    expect(onSettingsUpdated).toHaveBeenCalledWith(
      expect.objectContaining({ captionBarHeight: 212 }),
    );

    // Dragging beyond upper limit clamps to 420
    fireEvent.pointerMove(handle, { pointerId: 1, button: 0, screenY: 300 });
    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("preview_caption_bar_height", {
        height: 420,
      });
    });

    fireEvent.pointerUp(handle, { pointerId: 1, button: 0, screenY: 300 });
    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("set_caption_bar_height", {
        height: 420,
      });
    });
  });

  it("re-syncs native window height when dragged back to startHeight or interrupted by pointercancel", async () => {
    renderBar({ captionBarHeight: 132 });
    const handle = screen.getByRole("separator", {
      name: "자막바 상단 높이 조절 핸들",
    });

    // Drag up so preview runs, then drag back to original height and release
    fireEvent.pointerDown(handle, { pointerId: 2, button: 0, screenY: 900 });
    fireEvent.pointerMove(handle, { pointerId: 2, button: 0, screenY: 840 });
    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("preview_caption_bar_height", {
        height: 192,
      });
    });

    fireEvent.pointerMove(handle, { pointerId: 2, button: 0, screenY: 900 });
    fireEvent.pointerCancel(handle, { pointerId: 2, button: 0, screenY: 900 });
    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("set_caption_bar_height", {
        height: 132,
      });
    });
  });

  it("auto-follows latest captions to the bottom inside CaptionBarView", () => {
    const { rerender } = renderBar();
    const viewport = screen.getByLabelText("자막바 자막 피드");
    expect(viewport.style.scrollBehavior).toBe("auto");

    let scrollHeight = 260;
    let scrollTop = 0;
    Object.defineProperty(viewport, "clientHeight", {
      configurable: true,
      get: () => 84,
    });
    Object.defineProperty(viewport, "scrollHeight", {
      configurable: true,
      get: () => scrollHeight,
    });
    Object.defineProperty(viewport, "scrollTop", {
      configurable: true,
      get: () => scrollTop,
      set: (value: number) => {
        scrollTop = Math.max(0, Math.min(scrollHeight - 84, value));
      },
    });

    scrollHeight = 360;
    rerender(
      <CaptionBarView
        rows={[
          ...sampleRows,
          {
            sentenceId: "0002",
            sourceText: "Second line arriving in bar mode.",
            sourceState: "Partial",
            targetText: "두 번째 줄이 자막바에 도착했습니다.",
            translationState: "Pending",
            sourceLanguage: "en",
            engineName: "Fake",
            timestamp: "10:00:05",
          },
        ]}
        revision={2}
        settings={DEFAULT_SETTINGS}
        isRunning={true}
        onToggleStartStop={vi.fn()}
        onChangeLanguages={vi.fn()}
        onSettingsUpdated={vi.fn()}
      />,
    );

    expect(viewport.scrollTop).toBe(276);
  });

  it("invokes open_meeting_folder when clicking 폴더 열기 button", async () => {
    renderBar();
    fireEvent.click(screen.getByRole("button", { name: "폴더 열기" }));
    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("open_meeting_folder");
    });
  });
});
