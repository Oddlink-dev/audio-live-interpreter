import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { SettingsModal } from "../SettingsModal";
import { DEFAULT_SETTINGS } from "../../types/ali";

const invokeMock = vi.fn();

vi.mock("@tauri-apps/api/core", () => ({
  invoke: (...args: unknown[]) => invokeMock(...args),
}));

describe("SettingsModal", () => {
  beforeEach(() => {
    invokeMock.mockReset();
    invokeMock.mockImplementation(async (cmd: string, payload?: Record<string, unknown>) => {
      if (cmd === "update_settings") {
        return {
          ok: true,
          notice: null,
          settings: { ...DEFAULT_SETTINGS, ...((payload?.patch as object) ?? {}) },
          resolvedMinutesDir: "C:\\Program Files\\ALI\\meeting",
        };
      }
      return { ok: true, notice: null };
    });
    (window as unknown as Record<string, unknown>).__TAURI_INTERNALS__ = {};
  });

  afterEach(() => {
    delete (window as unknown as Record<string, unknown>).__TAURI_INTERNALS__;
  });

  it("wipes secret input fields immediately when the modal closes and reopens", () => {
    const onClose = vi.fn();
    const { rerender } = render(
      <SettingsModal
        isOpen={true}
        settings={DEFAULT_SETTINGS}
        devices={{ capture: [], render: [] }}
        secrets={{ hasSonioxKey: false, hasRemoteToken: false }}
        resolvedMinutesDir="D:\\Apps\\ALI\\meeting"
        onClose={onClose}
        onDevicesRefreshed={vi.fn()}
        onSecretsUpdated={vi.fn()}
        onSettingsApplied={vi.fn()}
        onShowNotice={vi.fn()}
      />,
    );

    const cohereInput = screen.getByLabelText(/^접속 토큰/) as HTMLInputElement;
    const sonioxInput = screen.getByLabelText(/^API 키 \(/) as HTMLInputElement;

    fireEvent.change(cohereInput, { target: { value: "secret-cohere-123" } });
    fireEvent.change(sonioxInput, { target: { value: "secret-soniox-456" } });
    expect(cohereInput.value).toBe("secret-cohere-123");
    expect(sonioxInput.value).toBe("secret-soniox-456");

    fireEvent.click(screen.getByRole("button", { name: "설정 닫기" }));
    expect(onClose).toHaveBeenCalledTimes(1);

    rerender(
      <SettingsModal
        isOpen={false}
        settings={DEFAULT_SETTINGS}
        devices={{ capture: [], render: [] }}
        secrets={{ hasSonioxKey: false, hasRemoteToken: false }}
        resolvedMinutesDir="D:\\Apps\\ALI\\meeting"
        onClose={onClose}
        onDevicesRefreshed={vi.fn()}
        onSecretsUpdated={vi.fn()}
        onSettingsApplied={vi.fn()}
        onShowNotice={vi.fn()}
      />,
    );

    rerender(
      <SettingsModal
        isOpen={true}
        settings={DEFAULT_SETTINGS}
        devices={{ capture: [], render: [] }}
        secrets={{ hasSonioxKey: false, hasRemoteToken: false }}
        resolvedMinutesDir="D:\\Apps\\ALI\\meeting"
        onClose={onClose}
        onDevicesRefreshed={vi.fn()}
        onSecretsUpdated={vi.fn()}
        onSettingsApplied={vi.fn()}
        onShowNotice={vi.fn()}
      />,
    );

    expect((screen.getByLabelText(/^접속 토큰/) as HTMLInputElement).value).toBe("");
    expect((screen.getByLabelText(/^API 키 \(/) as HTMLInputElement).value).toBe("");
  });

  it("displays resolved default meeting path and restores null on default reset", async () => {
    const onClose = vi.fn();
    const onSettingsApplied = vi.fn();

    render(
      <SettingsModal
        isOpen={true}
        settings={{ ...DEFAULT_SETTINGS, minutesFolderPath: "D:\\CustomMinutes" }}
        devices={{ capture: [], render: [] }}
        secrets={{ hasSonioxKey: false, hasRemoteToken: false }}
        resolvedMinutesDir={"D:\\Apps\\ALI\\meeting"}
        onClose={onClose}
        onDevicesRefreshed={vi.fn()}
        onSecretsUpdated={vi.fn()}
        onSettingsApplied={onSettingsApplied}
        onShowNotice={vi.fn()}
      />,
    );

    expect(screen.getByText("D:\\Apps\\ALI\\meeting")).toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: "기본값 복원" }));
    const folderInput = screen.getByLabelText("회의록 저장 폴더 경로") as HTMLInputElement;
    expect(folderInput.value).toBe("");

    const saveButtons = screen.getAllByRole("button", { name: "저장" });
    fireEvent.click(saveButtons[saveButtons.length - 1]);
    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("update_settings", {
        patch: expect.objectContaining({
          minutesFolderPath: null,
        }),
      });
    });
  });

  it("renders auto-record checkbox checked by default and submits autoRecord patch when toggled", async () => {
    render(
      <SettingsModal
        isOpen={true}
        settings={DEFAULT_SETTINGS}
        devices={{ capture: [], render: [] }}
        secrets={{ hasSonioxKey: false, hasRemoteToken: false }}
        resolvedMinutesDir={"D:\\Apps\\ALI\\meeting"}
        onClose={vi.fn()}
        onDevicesRefreshed={vi.fn()}
        onSecretsUpdated={vi.fn()}
        onSettingsApplied={vi.fn()}
        onShowNotice={vi.fn()}
      />,
    );

    const checkbox = screen.getByRole("checkbox", {
      name: "통역 시작 시 자동 녹음 (MP3)",
    }) as HTMLInputElement;
    expect(checkbox.checked).toBe(true);

    fireEvent.click(checkbox);
    expect(checkbox.checked).toBe(false);

    const saveButtons = screen.getAllByRole("button", { name: "저장" });
    fireEvent.click(saveButtons[saveButtons.length - 1]);
    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith("update_settings", {
        patch: expect.objectContaining({
          autoRecord: false,
        }),
      });
    });
  });
});
