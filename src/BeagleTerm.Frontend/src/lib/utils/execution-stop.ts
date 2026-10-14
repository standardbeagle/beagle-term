/**
 * The Stop / Dismiss control every running execution block carries.
 *
 * Nothing may sit at "Running..." for good. A block whose command never started (the reply was
 * lost, the daemon went away, routing threw), one whose cancel the server never confirms, and a
 * queued command alike must be stoppable from the block itself — and, when the server cannot be
 * made to agree, dismissable here, by the page alone.
 *
 * One control per block, three states, read off the execution only (so it survives a desktop
 * switch — no-dom-state rule):
 *
 *   stop      running, nothing asked yet. Sends `sm:cancel` for THIS block's id to its own
 *             session manager (or kills its inline PTY, or ends its agent request).
 *   stopping  asked, waiting for the server to settle the block.
 *   dismiss   the server has not confirmed in time, refused, or cannot be reached: ending the
 *             block is now the page's own act.
 */
import type { Execution } from '$lib/types';

export type StopControl = 'stop' | 'stopping' | 'dismiss';

type StopFields = Pick<Execution, 'endTime' | 'stopRequested' | 'stopEscalated'>;

/** The control a block shows, or null once it has ended. */
export function stopControlFor(execution: StopFields): StopControl | null {
  if (execution.endTime) return null;
  if (execution.stopEscalated) return 'dismiss';
  if (execution.stopRequested) return 'stopping';
  return 'stop';
}

/**
 * The one control for a whole queue (the "Running... (N queued)" line): Stop while anything in it
 * has not been asked to stop, then Dismiss once something has escalated, else Stopping.
 *
 * Stop first so one click never both asks and gives up: the user sees "Stop all", then — only for
 * what the server did not settle — "Dismiss all".
 *
 * `orphanIds` counts ids still listed as running with no block behind them (the block was cleared
 * while it ran). There is nothing to wait on for those, so they are dismissable at once.
 */
export function queueStopControl(
  executions: readonly StopFields[],
  orphanIds = 0
): StopControl | null {
  const controls = executions.map(stopControlFor).filter((c): c is StopControl => c !== null);
  if (controls.includes('stop')) return 'stop';
  if (controls.includes('dismiss') || orphanIds > 0) return 'dismiss';
  if (controls.includes('stopping')) return 'stopping';
  return null;
}

/** Button text, shared by the block header and the queue line. */
export function stopControlLabel(control: StopControl, all = false): string {
  switch (control) {
    case 'stop': return all ? 'Stop all' : 'Stop';
    case 'stopping': return 'Stopping…';
    case 'dismiss': return all ? 'Dismiss all' : 'Dismiss';
  }
}
