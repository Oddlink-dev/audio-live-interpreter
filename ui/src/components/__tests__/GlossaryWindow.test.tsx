import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { GlossaryWindow } from "../GlossaryWindow";
import { DEFAULT_SETTINGS, type SettingsDto } from "../../types/ali";

const invokeMock = vi.fn();

vi.mock("@tauri-apps/api/core", () => ({
  invoke: (...args: unknown[]) => invokeMock(...args),
}));

describe("GlossaryWindow", () => {
  beforeEach(() => {
    invokeMock.mockReset();
    invokeMock.mockImplementation(async (cmd: string, payload?: Record<string, unknown>) => {
      if (cmd === "update_settings") {
        const patch = (payload?.patch ?? {}) as Partial<SettingsDto>;
        return {
          ok: true,
          notice: null,
          settings: { ...DEFAULT_SETTINGS, ...patch },
        };
      }
      if (cmd === "apply_glossary_to_current_captions") {
        return {
          ok: true,
          notice: "현재 자막 2개 항목을 용어사전으로 교정했습니다.",
        };
      }
      return { ok: true, notice: null };
    });
    (window as unknown as Record<string, unknown>).__TAURI_INTERNALS__ = {};
  });

  afterEach(() => {
    delete (window as unknown as Record<string, unknown>).__TAURI_INTERNALS__;
  });

  it("adds and deletes replacement rules and triggers retroactive caption correction", async () => {
    const onSettingsUpdated = vi.fn();
    const { rerender } = render(
      <GlossaryWindow
        settings={DEFAULT_SETTINGS}
        onSettingsUpdated={onSettingsUpdated}
      />,
    );

    fireEvent.change(screen.getByLabelText("틀린 표현"), {
      target: { value: "실팩스" },
    });
    fireEvent.change(screen.getByLabelText("바른 표현"), {
      target: { value: "Silfex" },
    });
    fireEvent.click(screen.getByRole("button", { name: "추가" }));

    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("update_settings", {
        patch: {
          glossaryEntries: [{ wrong: "실팩스", correct: "Silfex" }],
          glossaryHints: [],
        },
      });
    });

    const updated: SettingsDto = {
      ...DEFAULT_SETTINGS,
      glossaryEntries: [{ wrong: "실팩스", correct: "Silfex" }],
    };
    rerender(
      <GlossaryWindow
        settings={updated}
        onSettingsUpdated={onSettingsUpdated}
      />,
    );

    fireEvent.click(screen.getByRole("button", { name: "현재 자막 일괄 교정" }));
    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("apply_glossary_to_current_captions");
    });
    expect(
      await screen.findByText("현재 자막 2개 항목을 용어사전으로 교정했습니다."),
    ).toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: "실팩스 규칙 삭제" }));
    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("update_settings", {
        patch: {
          glossaryEntries: [],
          glossaryHints: [],
        },
      });
    });
  });

  it("parses and saves comma/newline-separated domain hint terms", async () => {
    const onSettingsUpdated = vi.fn();
    render(
      <GlossaryWindow
        settings={DEFAULT_SETTINGS}
        onSettingsUpdated={onSettingsUpdated}
      />,
    );

    fireEvent.change(screen.getByLabelText("고유명사 힌트 입력"), {
      target: { value: "Silfex, TGV\nXCIM\ntgv" },
    });
    fireEvent.click(screen.getByRole("button", { name: "힌트 저장" }));

    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("update_settings", {
        patch: {
          glossaryEntries: [],
          glossaryHints: ["Silfex", "TGV", "XCIM"],
        },
      });
    });
  });
});
