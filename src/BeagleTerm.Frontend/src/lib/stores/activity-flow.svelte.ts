/**
 * No ring or orb reads this any more: a working ring turns for as long as the turn is open (processRingFlow), because
 * holding it still 4 s after the last output made an agent that was thinking look stopped. Kept as the daemon's fact
 * for whatever needs to know whether output is arriving right now.
 *
 * Which working terminals' activity is flowing right now — the daemon's word (`ActivityFlow.cs`), pushed as
 * `process:flow {flowing, stopped}` on change and listed as `process:listActivity {flowing}`. A working ring turns for
 * these and holds still, lit where it stopped, for every other working terminal: it turns while output or tool calls
 * arrive and stops 4 s after the last of them, instead of turning for as long as the terminal is working (and being cut
 * off after 20 s by the animation budget, which made a busy agent look dead).
 *
 * The ONE shared driver for every ring: no ring keeps a timer, and nothing here keeps one either — the tail is the
 * daemon's, which sees every terminal's output (a window sees only the terminals it attached).
 *
 * Absence means "not flowing". An older daemon sends nothing, so its rings never turn — the hosts that ask
 * (`processRingFlow`) fall back to the old always-turning ring for a working terminal of a host that never said.
 */
import { flushSync } from 'svelte';
import { SvelteSet } from 'svelte/reactivity';
import { on } from './messages';

export interface FlowPayload {
  flowing?: unknown;
  stopped?: unknown;
}

function ids(raw: unknown): string[] {
  return Array.isArray(raw) ? raw.filter((x): x is string => typeof x === 'string' && x.length > 0 && x.length <= 128) : [];
}

export function createActivityFlow() {
  const flowing = new SvelteSet<string>();
  /** The session managers whose daemon has said anything about flow: a host that never did is an older daemon. */
  let heard = $state(false);
  let unsubs: Array<() => void> = [];

  function apply(payload: FlowPayload) {
    heard = true;
    for (const id of ids(payload?.stopped)) flowing.delete(id);
    for (const id of ids(payload?.flowing)) flowing.add(id);
    flushSync();
  }

  return {
    /** Reactive: whether this terminal's activity is flowing. */
    has(processId: string | undefined | null): boolean {
      return !!processId && flowing.has(processId);
    },
    /** Reactive: whether any daemon has spoken about flow (an older one never does). */
    get heard(): boolean {
      return heard;
    },
    apply,
    /** A listing row (`process:listActivity`): it is as of the reply, newer than any push before it. */
    listed(processId: string | undefined, isFlowing: unknown) {
      if (!processId) return;
      if (isFlowing === true) { heard = true; flowing.add(processId); }
      else flowing.delete(processId);
    },
    forget(processId: string | undefined) {
      if (processId) flowing.delete(processId);
    },
    start() {
      if (unsubs.length) return;
      unsubs = [
        on<FlowPayload>('process:flow', apply),
        on<{ processId?: string }>('process:exited', (p) => { if (p?.processId) { flowing.delete(p.processId); flushSync(); } }),
        // A terminal that is gone (state unknown, `gone`) or no longer working does not flow, whatever was missed.
        on<{ processId?: string; state?: string }>('process:activity', (p) => {
          if (p?.processId && p.state !== 'working' && flowing.has(p.processId)) { flowing.delete(p.processId); flushSync(); }
        })
      ];
    },
    stop() {
      for (const u of unsubs) u();
      unsubs = [];
    },
    /** Test seam. */
    reset() {
      flowing.clear();
      heard = false;
    }
  };
}

export const activityFlow = createActivityFlow();
activityFlow.start();
