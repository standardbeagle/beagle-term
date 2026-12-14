/**
 * Automatic live upgrades in progress or just done, by connection key (`connection:liveUpgrade`), for the connection
 * badge. A status only: this store posts nothing — no toast, no notice, no inbox entry (utils/live-upgrade.ts).
 *
 * "upgraded" settles on its own: a timer re-reads the clock when it is due, so the badge goes back to the plain host tag
 * without anything else changing.
 */
import { flushSync } from 'svelte';
import { on } from './messages';
import { tryRequest } from './rpc';
import { applyLiveUpgrade, visibleUpgrade, settleAfterMs, type LiveUpgradeStatus } from '$lib/utils/live-upgrade';

function createLiveUpgradeStore() {
  let statuses = $state<Record<string, LiveUpgradeStatus>>({});
  /** Bumped when a status may have settled, so readers re-evaluate against the clock. */
  let tick = $state(0);
  const timers = new Map<string, ReturnType<typeof setTimeout>>();
  let unsub: (() => void) | null = null;

  function clearTimer(key: string) {
    const t = timers.get(key);
    if (t) clearTimeout(t);
    timers.delete(key);
  }

  function settleLater(key: string, ms: number) {
    clearTimer(key);
    timers.set(key, setTimeout(() => {
      timers.delete(key);
      if (!visibleUpgrade(statuses[key], Date.now())) {
        const { [key]: _gone, ...rest } = statuses;
        statuses = rest;
      }
      tick++;
    }, ms));
  }

  function apply(raw: unknown, now = Date.now()) {
    const change = applyLiveUpgrade(raw, now);
    if (!change) return;
    const { key, status } = change;
    if (status) {
      statuses = { ...statuses, [key]: status };
      settleLater(key, settleAfterMs(status));
    } else if (key in statuses) {
      clearTimer(key);
      const { [key]: _gone, ...rest } = statuses;
      statuses = rest;
    }
  }

  return {
    initialize(): () => void {
      unsub?.();
      unsub = on<unknown>('connection:liveUpgrade', (payload) => {
        apply(payload);
        flushSync();
      });
      return () => {
        unsub?.();
        unsub = null;
      };
    },

    /** Applies one report (the subscription's own path; tests call it directly). */
    apply,

    /**
     * "Upgrade now" on a pending upgrade: the backend tells the daemon's waiting plan to proceed, and the waiting
     * upgrade carries it out (the chats it waited for are cut off, and resume). The badge moves on by its own reports.
     */
    upgradeNow(key: string | null | undefined): void {
      if (!key || statuses[key]?.phase !== 'pending') return;
      void tryRequest('connection:replaceServer', { connectionKey: key, when: 'now' });
    },

    /** The status to show on `key`'s badge now, or null. */
    statusOf(key: string | null | undefined, now = Date.now()): LiveUpgradeStatus | null {
      void tick;
      return key ? visibleUpgrade(statuses[key], now) : null;
    },

    reset(): void {
      for (const key of [...timers.keys()]) clearTimer(key);
      statuses = {};
    }
  };
}

export const liveUpgradeStore = createLiveUpgradeStore();
