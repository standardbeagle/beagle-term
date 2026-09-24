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
 */

export interface ActivityClock {
  /** Epoch ms, advanced every tick while the clock is held. Reactive. */
  readonly now: number;
  /** How many holders currently keep the clock running. */
  readonly holders: number;
  /** Start (or join) the clock. Returns an idempotent release. */
  acquire(): () => void;
}

export function createActivityClock(intervalMs = 1000): ActivityClock {
  let now = $state(Date.now());
  let holders = 0;
  let timer: ReturnType<typeof setInterval> | null = null;

  function acquire(): () => void {
    holders++;
    if (timer === null) {
      // The clock was stopped, so `now` may be arbitrarily old: bring it to the present at once
      // rather than one interval late.
      now = Date.now();
      timer = setInterval(() => { now = Date.now(); }, intervalMs);
    }
    let released = false;
    return () => {
      if (released) return;
      released = true;
      holders--;
      if (holders === 0 && timer !== null) {
        clearInterval(timer);
        timer = null;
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
