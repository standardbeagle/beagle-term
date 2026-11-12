/**
 * Which terminal programs Ctrl+Z has suspended, as the daemon reports them (`process:suspended` /
 * `process:resumed`), keyed by DAEMON process id. The daemon owns the answer: on Linux/WSL/SSH it gives
 * each PTY program a job-control parent and sees the stop in /proc (SessionServer `JobControlParent`),
 * and it re-sends a standing suspension to a client that attaches later, so a reload still knows.
 *
 * A suspended program holds its terminal but does nothing, which is why the block is moved into the
 * dock rather than left in front: the prompt is the user's again, and the dock card says what is
 * waiting. Bringing it back to the front is `fg` — `resume`.
 */
import { flushSync } from 'svelte';
import { on } from './messages';
import { tryRequest } from './rpc';

export interface ProcessSuspensionListener {
  suspended?(processId: string, sessionManagerId: string | undefined): void;
  resumed?(processId: string): void;
}

interface SuspensionPayload {
  processId?: string;
  sessionManagerId?: string;
}

function createProcessSuspensionStore() {
  // processId -> the session manager it runs under ('' when the daemon named none).
  let suspended = $state<Record<string, string>>({});
  let unsubs: Array<() => void> = [];
  const listeners = new Set<ProcessSuspensionListener>();

  function markSuspended(payload: SuspensionPayload) {
    const id = payload.processId;
    if (!id) return;
    const smId = payload.sessionManagerId ?? '';
    if (suspended[id] === smId) return;
    suspended = { ...suspended, [id]: smId };
    flushSync();
    for (const l of listeners) l.suspended?.(id, payload.sessionManagerId || undefined);
  }

  function forget(id: string | undefined) {
    if (!id || !(id in suspended)) return;
    const { [id]: _gone, ...rest } = suspended;
    suspended = rest;
    flushSync();
    for (const l of listeners) l.resumed?.(id);
  }

  /**
   * `fg`: continues a suspended program. A no-op for one that is not suspended, so every route that
   * brings a terminal to the front may call it. The marker clears on the daemon's `process:resumed`,
   * or here when the daemon says it was not suspended after all (resumed by something else).
   */
  async function resume(processId: string | undefined, sessionManagerId?: string): Promise<boolean> {
    if (!processId || !(processId in suspended)) return false;
    const smId = sessionManagerId ?? (suspended[processId] || undefined);
    const outcome = await tryRequest<{ processId?: string; resumed?: boolean; suspended?: boolean }>(
      'process:resume',
      smId ? { processId, sessionManagerId: smId } : { processId },
      { resultTypes: ['process:resume:result'], errorTypes: ['process:error'] }
    );
    if (!outcome.ok) return false;
    if (outcome.value.suspended === false) forget(processId);
    return outcome.value.resumed === true;
  }

  return {
    isSuspended(processId: string | undefined): boolean {
      return !!processId && processId in suspended;
    },
    resume,
    markSuspended,
    forget,
    subscribe(listener: ProcessSuspensionListener): () => void {
      listeners.add(listener);
      return () => { listeners.delete(listener); };
    },
    start() {
      if (unsubs.length) return;
      try {
        unsubs = [
          on<SuspensionPayload>('process:suspended', markSuspended),
          on<SuspensionPayload>('process:resumed', (p) => forget(p.processId)),
          on<SuspensionPayload>('process:exited', (p) => forget(p.processId))
        ];
      } catch (err) {
        // No message bus yet (a unit test whose hoisted `messages` mock is still in its TDZ when this
        // module is imported, SSR). Direct callers still work; a test that needs the events calls
        // start() itself. Logged, not swallowed — silence here reads like a daemon that never said.
        for (const u of unsubs) u();
        unsubs = [];
        // eslint-disable-next-line no-console
        console.warn('[process-suspension] could not subscribe to process events', err);
      }
    },
    stop() {
      for (const u of unsubs) u();
      unsubs = [];
    },
    /** Test seam. */
    reset() {
      suspended = {};
    }
  };
}

export const processSuspension = createProcessSuspensionStore();
processSuspension.start();
