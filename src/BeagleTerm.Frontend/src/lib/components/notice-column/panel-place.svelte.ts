/**
 * Where the window's one panel is drawn and how big (NoticeColumn): at the side, as wide as the user made it or as what it
 * shows would like; over the tiles; or popped out, whole inside the window.
 */
import { onMount, setContext } from 'svelte';
import { noticeColumn, NOTICE_COLUMN_MIN_WIDTH } from '$lib/stores/notice-column.svelte';
import { panelFittingWidth, panelMaxWidth, PANEL_PAGE_WIDTH, PANEL_TEXT_WIDTH, TIGHT_HEIGHT, type Area, type NoticePlacement } from '$lib/utils/notice-placement';
import { startPointerDrag } from '$lib/utils/pointer-drag';
import { firstRect, fitRect, moveRect, resizeRect, type Edge } from '$lib/utils/floating-rect';
import { PAGE_WANTS } from '$lib/components/surfaces/page-room';

/** What stands left and right of a page in its card. */
const PAGE_MARGINS = 30;

interface PanelPlaceOptions {
  /** The area it shares with the tiles, once measured. */
  area(): Area | null;
  /** Beside the desktops or over them, while it is not popped out. */
  placement(): NoticePlacement;
  /** A page is shown. */
  paged(): boolean | undefined;
  /** The user took the resize handle, or let it go. */
  onResizing(dragging: boolean): void;
}

/** Called while the panel's component is set up: pages in it say how wide they would like to be through its context. */
export function createPanelPlace(options: PanelPlaceOptions) {
  const area = $derived(options.area());
  const placement = $derived(options.placement());
  const paged = $derived(options.paged());
  let stopDrag: (() => void) | null = null;
  let resizing = $state(false);

  const popped = $derived(noticeColumn.popped);
  let room = $state.raw({ width: window.innerWidth, height: window.innerHeight });
  /** Where it is drawn: the user's place, made to fit the window as it is now. */
  const rect = $derived(popped ? fitRect(noticeColumn.rect ?? firstRect(room), room) : null);

  function popOut() {
    if (!popped && !noticeColumn.rect) noticeColumn.setRect(firstRect(room));
    noticeColumn.setPopped(!popped);
  }

  /** Moves the popped-out panel (`edge` null) or one of its edges with the pointer. */
  function startFloatDrag(e: PointerEvent, edge: Edge | null, immediate = true) {
    if (!rect) return;
    const from = rect;
    const startX = e.clientX;
    const startY = e.clientY;
    stopDrag = startPointerDrag(e, {
      el: e.currentTarget as HTMLElement,
      immediate,
      onStart: () => (resizing = true),
      onMove: (ev) => {
        const dx = ev.clientX - startX;
        const dy = ev.clientY - startY;
        noticeColumn.setRect(edge ? resizeRect(from, edge, dx, dy, room) : moveRect(from, dx, dy, room), false);
      },
      onEnd: (commit) => {
        stopDrag = null;
        resizing = false;
        noticeColumn.setRect(commit ? noticeColumn.rect : from, commit);
      }
    });
  }

  function floatKey(e: KeyboardEvent, edge: Edge | null) {
    const step = e.shiftKey ? 64 : 16;
    const [dx, dy] = { ArrowLeft: [-step, 0], ArrowRight: [step, 0], ArrowUp: [0, -step], ArrowDown: [0, step] }[e.key] ?? [0, 0];
    if (!rect || (!dx && !dy)) return;
    e.preventDefault();
    e.stopPropagation();
    noticeColumn.setRect(edge ? resizeRect(rect, edge, dx, dy, room) : moveRect(rect, dx, dy, room));
  }

  const atSide = $derived(!popped && placement === 'side');
  const low = $derived((rect ?? area)?.height !== undefined && (rect ?? area)!.height < 420);
  /** A page on a narrow panel needs the height too. */
  const narrow = $derived(rect ? rect.width < 480 : placement === 'sheet');
  /** What a page on screen would like, once it said so (SurfaceFrame): a wide table or picture asks for more than text. */
  let wants = $state.raw<{ key: string; width: number } | null>(null);
  setContext(PAGE_WANTS, (width: number) => {
    const key = noticeColumn.shownKey;
    if (key) wants = { key, width: width + PAGE_MARGINS };
  });
  const maxWidth = $derived(area ? panelMaxWidth(area.width) : NOTICE_COLUMN_MIN_WIDTH);
  const fitting = $derived(Math.max(paged ? PANEL_PAGE_WIDTH : PANEL_TEXT_WIDTH, wants && wants.key === noticeColumn.shownKey ? wants.width : 0));
  /** Its width at the side: the user's as far as the area allows, else what its content would like. */
  const width = $derived(!area ? noticeColumn.width ?? PANEL_TEXT_WIDTH
    : noticeColumn.width !== null ? Math.min(maxWidth, noticeColumn.width) : panelFittingWidth(area.width, fitting));
  /** A page that wants more than the column it has beside its answers: they stand below it. */
  const widePage = $derived(!!wants && wants.key === noticeColumn.shownKey && wants.width > (rect?.width ?? (atSide ? width : area?.width ?? width)) * 0.6);
  const tight = $derived(rect ? rect.height < 300 : !!area && area.height < TIGHT_HEIGHT);

  function startResize(e: PointerEvent) {
    const startX = e.clientX;
    const startWidth = width;
    const chosen = noticeColumn.width;
    let moved = false;
    // Docked on the right, dragging the left edge leftwards widens it. The placement does not change during a drag (NoticeFrame).
    stopDrag = startPointerDrag(e, {
      el: e.currentTarget as HTMLElement,
      immediate: true,
      onStart: () => {
        // The tiles are held at the width they have before the panel leaves their row.
        options.onResizing(true);
        resizing = true;
      },
      onMove: (ev) => {
        moved = true;
        setWidth(startWidth - (ev.clientX - startX), false);
      },
      onEnd: (commit) => {
        stopDrag = null;
        resizing = false;
        // A press that never moved chose nothing: a panel that fits its content goes on fitting it.
        if (moved) noticeColumn.setWidth(commit ? noticeColumn.width : chosen, commit);
        options.onResizing(false);
      }
    });
  }

  /** Within what this area allows: dragging past it must not store more than was seen. */
  const setWidth = (w: number, keep = true) => noticeColumn.setWidth(Math.min(maxWidth, w), keep);

  function resizeKey(e: KeyboardEvent) {
    const step = e.shiftKey ? 64 : 16;
    if (e.key === 'ArrowLeft') setWidth(width + step);
    else if (e.key === 'ArrowRight') setWidth(width - step);
    else if (e.key === 'Home') setWidth(maxWidth);
    else if (e.key === 'End') setWidth(NOTICE_COLUMN_MIN_WIDTH);
    else return;
    e.preventDefault();
  }

  onMount(() => {
    // A drag in flight when this unmounts would strand its listeners, and the frame would wait for its end.
    return () => stopDrag?.();
  });

  return {
    /** The user took its edge, or its top while it is popped out. */
    get resizing() { return resizing; },
    get popped() { return popped; },
    get rect() { return rect; },
    get atSide() { return atSide; },
    get low() { return low; },
    get narrow() { return narrow; },
    get maxWidth() { return maxWidth; },
    get width() { return width; },
    get widePage() { return widePage; },
    get tight() { return tight; },
    /** The window has another size. */
    measure(): void { room = { width: window.innerWidth, height: window.innerHeight }; },
    popOut, startFloatDrag, floatKey, startResize, resizeKey
  };
}
