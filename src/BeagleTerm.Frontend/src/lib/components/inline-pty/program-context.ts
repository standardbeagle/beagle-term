/** The directory and title the program reports of itself, kept with the block. */
import { desktopStore } from '$lib/stores/desktop.svelte';
import type { PtyBlock, BlockProps } from './block.svelte';

export function createProgramContext(block: PtyBlock, props: BlockProps) {
  /**
   * The directory/title the program last reported in-band, waiting to be written to the block's
   * render state. Throttled: a busy program (Claude Code animates its title) reports many times a
   * second, and each write is a store mutation the header re-renders on.
   */
  let pendingContext: { cwd?: string; title?: string } = {};
  let contextTimeoutId: ReturnType<typeof setTimeout> | null = null;
  const CONTEXT_REPORT_MS = 500;

  function reportContext(update: { cwd?: string; title?: string }) {
    if (block.destroyed) return;
    pendingContext = { ...pendingContext, ...update };
    if (contextTimeoutId !== null) return;
    contextTimeoutId = setTimeout(() => {
      contextTimeoutId = null;
      if (block.destroyed) return;
      flushContext(props.executionId);
    }, CONTEXT_REPORT_MS);
  }
  function flushContext(executionId: string) {
    const update = pendingContext;
    pendingContext = {};
    const current = desktopStore.getExecutionRenderState(executionId);
    const changed: { cwd?: string; title?: string } = {};
    if (update.cwd !== undefined && update.cwd !== current?.cwd) changed.cwd = update.cwd;
    if (update.title !== undefined && update.title !== current?.title) changed.title = update.title;
    if (changed.cwd !== undefined || changed.title !== undefined) {
      desktopStore.updateExecutionRenderState(executionId, changed);
    }
  }

  function dispose() {
    if (contextTimeoutId !== null) clearTimeout(contextTimeoutId);
    contextTimeoutId = null;
    // A directory/title reported inside the throttle window: written after the batch for the
    // same reason as the screen (InlinePtyTerminal.svelte, teardown).
    if (pendingContext.cwd !== undefined || pendingContext.title !== undefined) {
      const executionId = props.executionId;
      queueMicrotask(() => flushContext(executionId));
    }
  }

  return {
    reportContext, dispose
  };
}
