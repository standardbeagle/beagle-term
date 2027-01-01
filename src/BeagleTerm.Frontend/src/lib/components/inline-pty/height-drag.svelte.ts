/** The drag of the bottom edge: the height the user chooses, kept with the block. */
import { desktopStore } from '$lib/stores/desktop.svelte';
import type { PtyBlock, BlockProps } from './block.svelte';
import type { LiveFit } from './live-fit.svelte';
import type { CardWindow } from './card-window.svelte';

export function createHeightDrag(block: PtyBlock, props: BlockProps, fit: LiveFit, card: CardWindow) {
  /** The user dragged the height: theirs, also when it is taller than the pane. */
  let userSized = $state(false);
  // ── Drag to resize ──────────────────────────────────────────────────────────
  // The wrapper's height is already a persisted, per-execution concern (`shrunkHeight`, see
  // the header comment), and the ResizeObserver on `containerRef` already reflows xterm and
  // tells the PTY about the new geometry — debounced, and applying xterm + backend together
  // so a TUI never reflows to a size the PTY has not been told about. So dragging only has
  // to move the height: everything downstream is existing machinery.
  const MIN_PTY_HEIGHT = 80;
  const MAX_PTY_HEIGHT = 2000;

  let resizingHeight = $state(false);
  let stopHeightDrag: (() => void) | null = null;

  function handleHeightResizeStart(e: MouseEvent) {
    // Fullscreen height is owned by the layout, not by this handle.
    if (props.isFullscreen || !block.wrapperRef || block.destroyed) return;
    e.preventDefault();
    e.stopPropagation();

    // The user is choosing this card's size: the console stops sizing it, and the drag starts from the terminal's
    // own height, not from the card's window onto it.
    if (card.cardWindowOn) { card.releaseCardWindow(); props.onUserSized?.(); }
    else if (props.cardSize) props.onUserSized?.();
    const startY = e.clientY;
    const startHeight = block.wrapperRef.getBoundingClientRect().height;
    // The user is choosing a size now: stop fitting to the output (and keep what is on screen).
    fit.endLiveFit(true);
    userSized = true;
    resizingHeight = true;

    function onMove(ev: MouseEvent) {
      if (!block.wrapperRef || block.destroyed) return;
      const next = Math.min(
        MAX_PTY_HEIGHT,
        Math.max(MIN_PTY_HEIGHT, startHeight + (ev.clientY - startY))
      );
      block.wrapperRef.style.height = `${Math.round(next)}px`;
      // The shrink-to-fit path sets this; a manual drag must clear it or a min-height
      // floor would silently win over the size the user just chose.
      block.wrapperRef.style.minHeight = 'auto';
    }

    function onUp() {
      finishHeightDrag();
    }

    function finishHeightDrag() {
      window.removeEventListener('mousemove', onMove);
      window.removeEventListener('mouseup', onUp);
      stopHeightDrag = null;
      resizingHeight = false;
      // Persist so the height survives the component being destroyed and rebuilt on a
      // desktop switch — DOM state does not survive that (`.claude/rules/no-dom-state`).
      if (block.wrapperRef && !block.destroyed && props.executionId) {
        const h = block.wrapperRef.style.height;
        if (h) desktopStore.updateExecutionRenderState(props.executionId, { shrunkHeight: h });
      }
    }

    stopHeightDrag = finishHeightDrag;
    window.addEventListener('mousemove', onMove);
    window.addEventListener('mouseup', onUp);
  }

  // A drag in flight when the component goes away would otherwise leave two window
  // listeners behind for every resized terminal (`.claude/rules/cleanup-on-destroy`).
  $effect(() => () => stopHeightDrag?.());

  return {
    get userSized() { return userSized; },
    get resizingHeight() { return resizingHeight; },
    handleHeightResizeStart
  };
}
