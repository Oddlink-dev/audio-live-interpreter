import {
  useCallback,
  useEffect,
  useLayoutEffect,
  useRef,
  useState,
  type DependencyList,
  type RefObject,
} from "react";

const OVERFLOW_EPSILON_PX = 2;
const PAUSE_DISTANCE_PX = 16;
const RESUME_DISTANCE_PX = 8;

const USER_SCROLL_KEYS = new Set([
  "ArrowUp",
  "ArrowDown",
  "PageUp",
  "PageDown",
  "Home",
  "End",
  " ",
]);

export interface UseAutoFollowOptions {
  viewportRef: RefObject<HTMLElement | null>;
  contentRef: RefObject<HTMLElement | null>;
  deps: DependencyList;
  initialFollowing?: boolean;
}

export interface UseAutoFollowReturn {
  isFollowing: boolean;
  hasOverflow: boolean;
  showLatestButton: boolean;
  jumpToLatest: () => void;
  pauseFollow: (scrollToTop?: boolean) => void;
  resumeFollow: () => void;
}

interface ScrollMetrics {
  maxScrollTop: number;
  distanceFromBottom: number;
  overflow: boolean;
}

function measureScroll(el: HTMLElement): ScrollMetrics {
  const maxScrollTop = Math.max(0, el.scrollHeight - el.clientHeight);
  const distanceFromBottom = maxScrollTop - el.scrollTop;
  const overflow = el.scrollHeight - el.clientHeight > OVERFLOW_EPSILON_PX;
  return { maxScrollTop, distanceFromBottom, overflow };
}

/**
 * Tracks live streaming captions at the bottom of a scroll container while
 * yielding immediately to upward user scrolling and resuming at the bottom.
 */
export function useAutoFollow({
  viewportRef,
  contentRef,
  deps,
  initialFollowing = true,
}: UseAutoFollowOptions): UseAutoFollowReturn {
  const [isFollowing, setIsFollowing] = useState<boolean>(initialFollowing);
  const [hasOverflow, setHasOverflow] = useState<boolean>(false);

  const isFollowingRef = useRef<boolean>(initialFollowing);
  const programmaticLockRef = useRef<boolean>(false);
  const unlockRafRef = useRef<number | null>(null);
  const unlockTimerRef = useRef<number | null>(null);

  const clearProgrammaticLock = useCallback(() => {
    programmaticLockRef.current = false;
    if (unlockRafRef.current !== null && typeof window !== "undefined") {
      window.cancelAnimationFrame(unlockRafRef.current);
      unlockRafRef.current = null;
    }
    if (unlockTimerRef.current !== null && typeof window !== "undefined") {
      window.clearTimeout(unlockTimerRef.current);
      unlockTimerRef.current = null;
    }
  }, []);

  const scheduleProgrammaticUnlock = useCallback(() => {
    if (typeof window === "undefined") {
      programmaticLockRef.current = false;
      return;
    }
    if (unlockRafRef.current !== null) {
      window.cancelAnimationFrame(unlockRafRef.current);
      unlockRafRef.current = null;
    }
    if (unlockTimerRef.current !== null) {
      window.clearTimeout(unlockTimerRef.current);
      unlockTimerRef.current = null;
    }
    unlockRafRef.current = window.requestAnimationFrame(() => {
      unlockRafRef.current = null;
      programmaticLockRef.current = false;
    });
    // Fallback if rAF is throttled in background windows.
    unlockTimerRef.current = window.setTimeout(() => {
      unlockTimerRef.current = null;
      programmaticLockRef.current = false;
    }, 32);
  }, []);

  const setFollowingState = useCallback((next: boolean) => {
    isFollowingRef.current = next;
    setIsFollowing((prev) => (prev !== next ? next : prev));
  }, []);

  const scrollToBottomSync = useCallback(
    (el: HTMLElement) => {
      const { maxScrollTop, overflow } = measureScroll(el);
      programmaticLockRef.current = true;
      el.scrollTop = maxScrollTop;
      scheduleProgrammaticUnlock();
      setHasOverflow((prev) => (prev !== overflow ? overflow : prev));
    },
    [scheduleProgrammaticUnlock],
  );

  const syncAfterLayout = useCallback(() => {
    const el = viewportRef.current;
    if (!el) return;
    if (isFollowingRef.current) {
      scrollToBottomSync(el);
    } else {
      const { overflow } = measureScroll(el);
      setHasOverflow((prev) => (prev !== overflow ? overflow : prev));
    }
  }, [scrollToBottomSync, viewportRef]);

  const jumpToLatest = useCallback(() => {
    setFollowingState(true);
    const el = viewportRef.current;
    if (el) {
      scrollToBottomSync(el);
    }
  }, [scrollToBottomSync, setFollowingState, viewportRef]);

  const resumeFollow = useCallback(() => {
    setFollowingState(true);
    const el = viewportRef.current;
    if (el) {
      scrollToBottomSync(el);
    }
  }, [scrollToBottomSync, setFollowingState, viewportRef]);

  const pauseFollow = useCallback(
    (scrollToTop = false) => {
      setFollowingState(false);
      const el = viewportRef.current;
      if (!el) return;
      if (scrollToTop) {
        programmaticLockRef.current = true;
        el.scrollTop = 0;
        scheduleProgrammaticUnlock();
      }
      const { overflow } = measureScroll(el);
      setHasOverflow((prev) => (prev !== overflow ? overflow : prev));
    },
    [scheduleProgrammaticUnlock, setFollowingState, viewportRef],
  );

  useLayoutEffect(() => {
    syncAfterLayout();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [syncAfterLayout, ...deps]);

  useEffect(() => {
    const viewport = viewportRef.current;
    if (!viewport) return;

    const handleUserIntent = (pauseIfAwayFromBottom: boolean) => {
      // Immediately yield programmatic scroll guard on any user scroll input.
      clearProgrammaticLock();
      if (!pauseIfAwayFromBottom) return;
      const { distanceFromBottom } = measureScroll(viewport);
      if (distanceFromBottom > PAUSE_DISTANCE_PX && isFollowingRef.current) {
        setFollowingState(false);
      }
    };

    const onWheel = (event: WheelEvent) => {
      handleUserIntent(event.deltaY < 0);
    };

    const onPointerDown = () => {
      handleUserIntent(false);
    };

    const onTouchStart = () => {
      handleUserIntent(false);
    };

    const onKeyDown = (event: KeyboardEvent) => {
      if (!USER_SCROLL_KEYS.has(event.key)) return;
      const upward =
        event.key === "ArrowUp" ||
        event.key === "PageUp" ||
        event.key === "Home";
      handleUserIntent(upward);
    };

    const onScroll = () => {
      const { distanceFromBottom, overflow } = measureScroll(viewport);
      setHasOverflow((prev) => (prev !== overflow ? overflow : prev));

      if (programmaticLockRef.current) {
        return;
      }

      if (distanceFromBottom > PAUSE_DISTANCE_PX) {
        if (isFollowingRef.current) {
          setFollowingState(false);
        }
      } else if (distanceFromBottom <= RESUME_DISTANCE_PX) {
        if (!isFollowingRef.current) {
          setFollowingState(true);
        }
      }
    };

    viewport.addEventListener("wheel", onWheel, { passive: true });
    viewport.addEventListener("pointerdown", onPointerDown, { passive: true });
    viewport.addEventListener("touchstart", onTouchStart, { passive: true });
    viewport.addEventListener("keydown", onKeyDown);
    viewport.addEventListener("scroll", onScroll, { passive: true });

    let observer: ResizeObserver | null = null;
    if (typeof ResizeObserver !== "undefined") {
      observer = new ResizeObserver(() => {
        syncAfterLayout();
      });
      observer.observe(viewport);
      if (contentRef.current) {
        observer.observe(contentRef.current);
      }
    }

    return () => {
      viewport.removeEventListener("wheel", onWheel);
      viewport.removeEventListener("pointerdown", onPointerDown);
      viewport.removeEventListener("touchstart", onTouchStart);
      viewport.removeEventListener("keydown", onKeyDown);
      viewport.removeEventListener("scroll", onScroll);
      observer?.disconnect();
      clearProgrammaticLock();
    };
  }, [
    clearProgrammaticLock,
    contentRef,
    setFollowingState,
    syncAfterLayout,
    viewportRef,
  ]);

  return {
    isFollowing,
    hasOverflow,
    showLatestButton: !isFollowing && hasOverflow,
    jumpToLatest,
    pauseFollow,
    resumeFollow,
  };
}
