/**
 * One shared clock for activity rings.
 *
 * `stalled` is time-based — measured from a chat's last output — so something has to re-evaluate
 * it while nothing else changes. Each ring used to either keep its own interval (AiChat) or not
 * tick at all (the overlay's switcher tabs, which therefore never showed stalled). This is the
 * one interval both read.
 *
 * Reference counted: the interval runs only while at least one holder has acquired it, and stops
 * when the last releases (cleanup-on-destroy). Holders acquire from an `$effect` and return the
 * release as its teardown, and only while their ring could actually move with time
 * (`chatNeedsClock`), so an idle or blocked chat costs nothing.
 *
 * Paused while nobody can see the page (minimized window, hidden tab — `pageVisibility`): the
 * holders stay, the interval stops, and `now` jumps to the present the moment the page is visible
 * again, so nothing reads a stale clock once it can be seen.
 */
import { pageVisibility, type VisibilitySource } from './page-visibility.svelte';

export interface ActivityClock {
  /** Epoch ms, advanced every tick while the clock is held. Reactive. */
  readonly now: number;
  /** How many holders currently keep the clock running. */
  readonly holders: number;
  /** Start (or join) the clock. Returns an idempotent release. */
  acquire(): () => void;
}

export function createActivityClock(intervalMs = 1000, visibility: VisibilitySource = pageVisibility): ActivityClock {
  let now = $state(Date.now());
  let holders = 0;
  let timer: ReturnType<typeof setInterval> | null = null;
  let unsubscribe: (() => void) | null = null;

  /**
   * The last holder let go in this same turn. A holder acquires from an `$effect` and releases in
   * its teardown, so an effect that RE-RUNS releases and acquires back to back; that is not a stop.
   */
  let justStopped = false;

  function run() {
    if (timer !== null || holders === 0 || !visibility.isVisible()) return;
    // The clock was stopped, so `now` may be arbitrarily old: bring it to the present at once
    // rather than one interval late — unless it stopped this turn, when it is as fresh as a running
    // clock's. Writing it then is what looped: a holder whose condition reads `now` (the pulse's
    // Inbox count is derived from it) is invalidated by its own acquire, re-runs, releases (the
    // clock stops), acquires (it starts, `now` is written again) — once per millisecond the re-run
    // takes, until Svelte throws effect_update_depth_exceeded and the rail stops drawing.
    if (!justStopped) now = Date.now();
    timer = setInterval(() => { now = Date.now(); }, intervalMs);
  }

  function halt() {
    if (timer === null) return;
    clearInterval(timer);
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
        if (!justStopped) {
          justStopped = true;
          queueMicrotask(() => { justStopped = false; });
        }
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

/** The app's shared activity clock (1s). */
export const activityClock = createActivityClock();

/**
 * A minute clock, for what moves on its own but only says minutes: a rate-limit window's "resets in 4h12m", how
 * long an idle chat has been open. An idle Claude panel with a quota held the 1s clock for that, so every open
 * panel re-rendered its header every second for as long as it was open.
 */
export const minuteClock = createActivityClock(60_000);
