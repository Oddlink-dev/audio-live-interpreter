import { useCallback, useEffect, useRef, useState } from "react";
import { tauriClient } from "../api/tauriClient";
import {
  clampCaptionBarHeight,
  type ActionResultDto,
} from "../types/ali";

export function useCaptionBarWindow() {
  const [windowMode, setWindowMode] = useState<"main" | "caption-bar" | "glossary">(() =>
    tauriClient.getWindowMode(),
  );
  const resizeTimerRef = useRef<number | null>(null);
  const isResizingNorthRef = useRef<boolean>(false);

  useEffect(() => {
    const syncMode = () => {
      const next = tauriClient.getWindowMode();
      setWindowMode(next);
      document.documentElement.dataset.view =
        next === "caption-bar" ? "bar" : next;
    };
    syncMode();
    window.addEventListener("popstate", syncMode);
    return () => window.removeEventListener("popstate", syncMode);
  }, []);

  useEffect(() => {
    document.documentElement.dataset.view =
      windowMode === "caption-bar" ? "bar" : windowMode;
  }, [windowMode]);

  useEffect(() => {
    if (windowMode !== "caption-bar") return;

    const scheduleSync = () => {
      if (isResizingNorthRef.current || tauriClient.isNorthResizeInProgress()) {
        return;
      }
      if (resizeTimerRef.current !== null) {
        window.clearTimeout(resizeTimerRef.current);
      }
      resizeTimerRef.current = window.setTimeout(() => {
        resizeTimerRef.current = null;
        if (isResizingNorthRef.current || tauriClient.isNorthResizeInProgress()) {
          return;
        }
        void tauriClient.syncCaptionBarBounds();
      }, 160);
    };

    const handlePointerUp = () => {
      if (!isResizingNorthRef.current) return;
      isResizingNorthRef.current = false;
      scheduleSync();
    };

    window.addEventListener("resize", scheduleSync);
    window.addEventListener("pointerup", handlePointerUp);
    return () => {
      window.removeEventListener("resize", scheduleSync);
      window.removeEventListener("pointerup", handlePointerUp);
      if (resizeTimerRef.current !== null) {
        window.clearTimeout(resizeTimerRef.current);
        resizeTimerRef.current = null;
      }
    };
  }, [windowMode]);

  const enterCaptionBar = useCallback(async (): Promise<ActionResultDto> => {
    return tauriClient.enterCaptionBar();
  }, []);

  const exitCaptionBar = useCallback(async (): Promise<ActionResultDto> => {
    return tauriClient.exitCaptionBar();
  }, []);

  const setBarHeight = useCallback(
    async (height: number): Promise<ActionResultDto> => {
      return tauriClient.setCaptionBarHeight(clampCaptionBarHeight(height));
    },
    [],
  );

  const setBarPin = useCallback(
    async (pinned: boolean): Promise<ActionResultDto> => {
      return tauriClient.setCaptionBarPin(pinned);
    },
    [],
  );

  const startNorthResize = useCallback(async () => {
    isResizingNorthRef.current = true;
    await tauriClient.startNorthResize();
  }, []);

  return {
    windowMode,
    setWindowMode,
    enterCaptionBar,
    exitCaptionBar,
    setBarHeight,
    setBarPin,
    startNorthResize,
  };
}
