import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import {
  EditableCaptionText,
  tokenizeCaptionWords,
} from "../EditableCaptionText";

describe("EditableCaptionText", () => {
  it("tokenizes English, Korean, underscores, curly apostrophes, and combining marks while preserving punctuation", () => {
    const sample = "We use silfax, foo_bar, let\u2019s, cafe\u0301, 실팩스를 & Gemma-3!";
    const tokens = tokenizeCaptionWords(sample);
    expect(tokens.map((t) => t.text).join("")).toBe(sample);
    expect(tokens.filter((t) => t.isWord).map((t) => t.text)).toEqual([
      "We",
      "use",
      "silfax",
      "foo_bar",
      "let\u2019s",
      "cafe\u0301",
      "실팩스를",
      "Gemma-3",
    ]);
  });

  it("opens inline input on word click and commits to glossary on Enter", async () => {
    const onCommit = vi.fn().mockResolvedValue(undefined);
    render(
      <EditableCaptionText
        text="We use silfax today."
        onCommitWord={onCommit}
      />,
    );

    fireEvent.click(screen.getByText("silfax"));

    const input = screen.getByLabelText(
      '"silfax" 단어 교정 입력',
    ) as HTMLInputElement;
    expect(input.value).toBe("silfax");

    fireEvent.change(input, { target: { value: "Silfex" } });
    fireEvent.keyDown(input, { key: "Enter" });

    await waitFor(() => {
      expect(onCommit).toHaveBeenCalledTimes(1);
      expect(onCommit).toHaveBeenCalledWith("silfax", "Silfex");
    });

    await waitFor(() => {
      expect(screen.queryByRole("textbox")).toBeNull();
    });
  });

  it("blocks key propagation during IME composition, navigation keys, and Escape", () => {
    const onCommit = vi.fn();
    const parentKeyDown = vi.fn();
    render(
      <div onKeyDown={parentKeyDown}>
        <EditableCaptionText text="실팩스 테스트" onCommitWord={onCommit} />
      </div>,
    );

    fireEvent.click(screen.getByText("실팩스"));
    const input = screen.getByRole("textbox") as HTMLInputElement;
    fireEvent.change(input, { target: { value: "실펙스" } });

    // IME composing Enter & compositionEnd immediate Enter must not commit or bubble
    fireEvent.compositionStart(input);
    fireEvent.keyDown(input, { key: "Enter", keyCode: 229 });
    fireEvent.compositionEnd(input);
    fireEvent.keyDown(input, { key: "Enter" });
    expect(onCommit).not.toHaveBeenCalled();
    expect(parentKeyDown).not.toHaveBeenCalled();

    // Navigation keys must not bubble to ancestor auto-follow handler
    fireEvent.keyDown(input, { key: " " });
    fireEvent.keyDown(input, { key: "ArrowDown" });
    fireEvent.keyDown(input, { key: "Home" });
    expect(parentKeyDown).not.toHaveBeenCalled();

    // Escape cancels and stops propagation
    fireEvent.keyDown(input, { key: "Escape" });
    expect(onCommit).not.toHaveBeenCalled();
    expect(parentKeyDown).not.toHaveBeenCalled();
    expect(screen.queryByRole("textbox")).toBeNull();
  });

  it("cancels editing safely when text shifts or disabled flips mid-edit", () => {
    const onCommit = vi.fn();
    const { rerender } = render(
      <EditableCaptionText text="We use silfax" onCommitWord={onCommit} />,
    );

    fireEvent.click(screen.getByText("silfax"));
    expect(screen.getByRole("textbox")).toBeTruthy();

    // Appending at end keeps target token identical -> input stays open
    rerender(
      <EditableCaptionText
        text="We use silfax today"
        onCommitWord={onCommit}
      />,
    );
    expect(screen.getByRole("textbox")).toBeTruthy();

    // Shifting prefix changes token at index -> input safely closes
    rerender(
      <EditableCaptionText
        text="Actually we use silfax today"
        onCommitWord={onCommit}
      />,
    );
    expect(screen.queryByRole("textbox")).toBeNull();

    // Disabled flip also clears editing state cleanly
    fireEvent.click(screen.getByText("silfax"));
    expect(screen.getByRole("textbox")).toBeTruthy();
    rerender(
      <EditableCaptionText
        text="Actually we use silfax today"
        disabled
        onCommitWord={onCommit}
      />,
    );
    rerender(
      <EditableCaptionText
        text="Actually we use silfax today"
        disabled={false}
        onCommitWord={onCommit}
      />,
    );
    expect(screen.queryByRole("textbox")).toBeNull();
  });

  it("prevents double-submit on rapid Enter and preserves draft if commit rejects", async () => {
    let resolveCommit: (() => void) | undefined;
    const onCommit = vi.fn(
      () =>
        new Promise<void>((resolve) => {
          resolveCommit = resolve;
        }),
    );

    render(
      <EditableCaptionText text="Check silfax" onCommitWord={onCommit} />,
    );
    fireEvent.click(screen.getByText("silfax"));
    const input = screen.getByRole("textbox");
    fireEvent.change(input, { target: { value: "Silfex" } });

    // Two synchronous Enter keydowns in the same tick
    fireEvent.keyDown(input, { key: "Enter" });
    fireEvent.keyDown(input, { key: "Enter" });
    expect(onCommit).toHaveBeenCalledTimes(1);

    resolveCommit?.();
    await waitFor(() => {
      expect(screen.queryByRole("textbox")).toBeNull();
    });

    // Rejection should not leave unhandled rejection and should keep draft visible
    const rejectingCommit = vi.fn().mockRejectedValue(new Error("ipc fail"));
    const { rerender } = render(
      <EditableCaptionText text="Check silfax" onCommitWord={rejectingCommit} />,
    );
    rerender(
      <EditableCaptionText text="Check silfax" onCommitWord={rejectingCommit} />,
    );
    fireEvent.click(screen.getAllByText("silfax")[1]);
    const input2 = screen.getByRole("textbox") as HTMLInputElement;
    fireEvent.change(input2, { target: { value: "Silfex2" } });
    fireEvent.keyDown(input2, { key: "Enter" });

    await waitFor(() => {
      expect(rejectingCommit).toHaveBeenCalledTimes(1);
    });
    expect((screen.getByRole("textbox") as HTMLInputElement).value).toBe(
      "Silfex2",
    );
  });

  it("does not commit when word is unchanged or cleared to blank", () => {
    const onCommit = vi.fn();
    render(
      <EditableCaptionText text="Hello world" onCommitWord={onCommit} />,
    );

    fireEvent.click(screen.getByText("Hello"));
    fireEvent.keyDown(screen.getByRole("textbox"), { key: "Enter" });
    expect(onCommit).not.toHaveBeenCalled();

    fireEvent.click(screen.getByText("world"));
    const input2 = screen.getByRole("textbox");
    fireEvent.change(input2, { target: { value: "   " } });
    fireEvent.keyDown(input2, { key: "Enter" });
    expect(onCommit).not.toHaveBeenCalled();
  });

  it("skips opening editor when user has drag-selected text to copy", () => {
    const spy = vi.spyOn(window, "getSelection").mockReturnValue({
      toString: () => "selected text",
    } as Selection);
    try {
      render(
        <EditableCaptionText text="Copy me please" onCommitWord={vi.fn()} />,
      );
      fireEvent.click(screen.getByText("Copy"));
      expect(screen.queryByRole("textbox")).toBeNull();
    } finally {
      spy.mockRestore();
    }
  });
});
