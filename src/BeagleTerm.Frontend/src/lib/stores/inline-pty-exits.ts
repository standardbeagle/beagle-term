/**
 * What an inline terminal's screen said when its program ended, for whoever is waiting on that one
 * block. The terminal component owns the screen (xterm's buffer), the store that started the block
 * owns what to do next; this is the narrow hand-off between them, keyed by execution id.
 *
 * Used by restart: a resumed `claude --continue` that exits because its conversation is running in
 * the background is followed by `claude attach <id>` (inline-pty-restart.ts).
 */

export interface InlinePtyExit {
  exitCode: number | null;
  /** The normal screen's text once output drained, trailing blank rows dropped. */
  screen: string;
}

type Listener = (exit: InlinePtyExit) => void;

const waiting = new Map<string, Listener>();

/** Calls `listener` once, when the block's program ends. Returns the cancel. */
export function onceInlinePtyExited(executionId: string, listener: Listener): () => void {
  waiting.set(executionId, listener);
  return () => {
    if (waiting.get(executionId) === listener) waiting.delete(executionId);
  };
}

/** Called by the terminal component; a no-op when nobody waits for this block. */
export function publishInlinePtyExited(executionId: string, exit: InlinePtyExit): void {
  const listener = waiting.get(executionId);
  if (!listener) return;
  waiting.delete(executionId);
  listener(exit);
}

/** Whether anyone waits on the block (the component skips reading its screen otherwise). */
export function isInlinePtyExitWatched(executionId: string): boolean {
  return waiting.has(executionId);
}
