/**
 * One clock for every "last activity" age the window shows (dock cards, rail rows, the Agents list, the why-line in
 * a hover). Ages are read at human scale (`formatAge`: tens of seconds under a minute, minutes under an hour, five
 * minutes past it), so nothing needs a finer tick than ten seconds — and one shared tick, aligned to the wall clock's
 * ten-second marks, makes every counter on screen move together instead of each card on its own phase.
 *
 * Ref-counted like `activity-clock`: the timer runs only while something showing an age holds it, and paused while
 * nobody can see the page; `now` jumps to the present when the page is visible again. A reader that renders a
 * formatted age only re-renders when the text changes, so a "3m" card costs nothing on the five ticks between.
 */
import { pageVisibility, type VisibilitySource } from './page-visibility.svelte';

export const HUMAN_TICK_MS = 10_000;

export interface HumanClock {
  /** Epoch ms, advanced on every aligned tick while held. Reactive. */
  readonly now: number;
  readonly holders: number;
  /** Start (or join) the clock. Returns an idempotent release. */
  acquire(): () => void;
}

export interface HumanClockDeps {
  visibility?: VisibilitySource;
  tickMs?: number;
  now?: () => number;
  setTimeout?: (fn: () => void, ms: number) => unknown;
  clearTimeout?: (h: unknown) => void;
}

export function createHumanClock(deps: HumanClockDeps = {}): HumanClock {
  const visibility = deps.visibility ?? pageVisibility;
  const tickMs = deps.tickMs ?? HUMAN_TICK_MS;
  const read = deps.now ?? (() => Date.now());
  const after = deps.setTimeout ?? ((fn: () => void, ms: number) => globalThis.setTimeout(fn, ms));
  const cancel = deps.clearTimeout ?? ((h: unknown) => globalThis.clearTimeout(h as ReturnType<typeof setTimeout>));
  let now = $state(read());
  let holders = 0;
  let timer: unknown = null;
  let unsubscribe: (() => void) | null = null;

  /** Waits for the next wall-clock mark (a multiple of the tick), so every holder's counter turns at once. */
  function schedule() {
    const at = read();
    timer = after(() => {
      timer = null;
      now = read();
      if (holders > 0 && visibility.isVisible()) schedule();
    }, tickMs - (at % tickMs));
  }

  function run() {
    if (timer !== null || holders === 0 || !visibility.isVisible()) return;
    now = read();
    schedule();
  }

  function halt() {
    if (timer === null) return;
    cancel(timer);
    timer = null;
  }

  function acquire(): () => void {
    holders++;
    unsubscribe ??= visibility.subscribe((visible) => (visible ? run() : halt()));
    run();
    let released = false;
    return () => {
      if (released) return;
      released = true;
      holders--;
      if (holders === 0) {
        halt();
        unsubscribe?.();
        unsubscribe = null;
      }
    };
  }

  return {
    get now() { return now; },
    get holders() { return holders; },
    acquire
  };
}

/** The app's shared human-scale clock. */
export const humanClock = createHumanClock();
