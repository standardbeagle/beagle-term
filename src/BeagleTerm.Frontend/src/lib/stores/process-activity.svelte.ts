/**
 * What the daemon thinks an ordinary terminal is doing — `needs-input` / `working` / `idle` — as
 * pushed in `process:activity`. The daemon owns the answer (it holds the screen, and outlives this
 * window); this store only remembers the latest one per process so a card can render it.
 *
 * Absence means "unknown", never "idle": an older daemon sends nothing, and a program the
 * classifier does not recognise is not reported at all.
 */
import { flushSync } from 'svelte';
import { on } from './messages';

export type DaemonActivity = 'needs-input' | 'working' | 'idle';

export interface ProcessActivity {
  state: DaemonActivity;
  /** The screen line that justified it (the question being asked), shown so a wrong guess is visible. */
  evidence?: string;
  lastOutputAt?: string;
}

interface ActivityPayload {
  processId?: string;
  state?: string;
  evidence?: string | null;
  lastOutputAt?: string | null;
}

const KNOWN = new Set<string>(['needs-input', 'working', 'idle']);

function createProcessActivityStore() {
  let byProcess = $state<Record<string, ProcessActivity>>({});
  let unsubs: Array<() => void> = [];

  function apply(payload: ActivityPayload) {
    const id = payload.processId;
    if (!id) return;
    // A state this build does not know is treated as no information, not as a guess.
    if (!payload.state || !KNOWN.has(payload.state)) {
      forget(id);
      return;
    }
    byProcess = {
      ...byProcess,
      [id]: {
        state: payload.state as DaemonActivity,
        evidence: payload.evidence ?? undefined,
        lastOutputAt: payload.lastOutputAt ?? undefined
      }
    };
    flushSync();
  }

  function forget(id: string) {
    if (!(id in byProcess)) return;
    const { [id]: _gone, ...rest } = byProcess;
    byProcess = rest;
    flushSync();
  }

  return {
    /** The daemon's latest word on a process, or undefined when it has said nothing. */
    get(processId: string | undefined): ProcessActivity | undefined {
      return processId ? byProcess[processId] : undefined;
    },
    /** The user typed into it: whatever it was waiting for has been answered. */
    answered: forget,
    apply,
    start() {
      if (unsubs.length) return;
      unsubs = [
        on<ActivityPayload>('process:activity', apply),
        on<{ processId?: string }>('process:exited', (p) => p.processId && forget(p.processId))
      ];
    },
    stop() {
      for (const u of unsubs) u();
      unsubs = [];
    },
    /** Test seam. */
    reset() {
      byProcess = {};
    }
  };
}

export const processActivity = createProcessActivityStore();
processActivity.start();
