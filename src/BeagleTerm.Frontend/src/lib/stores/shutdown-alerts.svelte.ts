/**
 * The host-level alert for a session server about to stop or be replaced.
 *
 * The daemon owns the decision (`ShutdownPlanner`): it warned every terminal on the host, holds the deadline, and
 * says which terminals are still working. This store keeps what the window was told per host
 * (`sm:shutdown-pending`, repeated when a terminal's readiness changes; `sm:shutdown-cancelled`;
 * `sm:shutdown-proceeding`) and passes the user's three choices back — Replace now (the daemon proceeds), Replace when
 * all idle (it waits for every terminal to be idle or waiting on you, or the deadline), Cancel. It raises no attention
 * per terminal: one alert for the host, shown by `ShutdownAlertBar`.
 */
import { flushSync } from 'svelte';
import { on } from './messages';
import { tryRequest } from './rpc';
import { sessionManagerStore } from './session-manager.svelte';
import { parseShutdownPlan, type ShutdownPlan } from '$lib/utils/shutdown-alert';

export type ShutdownChoice = 'now' | 'idle' | 'cancel';

export interface HostShutdown extends ShutdownPlan {
  hostKey: string;
  /** A session manager on the host: the daemon is addressed through it. */
  sessionId: string;
  /** The choice that has been sent and not yet answered. */
  busy: ShutdownChoice | null;
  /** The last choice's failure, in words. */
  error: string | null;
}

/** A proceeding plan is forgotten after this: the stop either took the host down or did not. */
export const PROCEEDING_SHOWN_MS = 30_000;

type Stamped = { sessionId?: string; sessionManagerId?: string };

const hostOf = (key: string | null | undefined) => key || 'local';

function createShutdownAlertStore() {
  let byHost = $state<Record<string, HostShutdown>>({});
  const unsubs: Array<() => void> = [];
  const timers = new Map<string, ReturnType<typeof setTimeout>>();
  // Which host a session manager is on, learned from its own `sm:connected` (the model may not be stored yet).
  const hostOfManager = new Map<string, string>();

  function stamp(p: Stamped): { hostKey: string; sessionId: string } | null {
    const sessionId = p.sessionId ?? p.sessionManagerId;
    if (!sessionId) return null;
    const known = hostOfManager.get(sessionId);
    if (known) return { hostKey: known, sessionId };
    // A manager nothing has placed on a host cannot be shown as a host's alert.
    const model = sessionManagerStore.getSessionManager(sessionId);
    return model ? { hostKey: hostOf(model.connectionKey), sessionId } : null;
  }

  function set(hostKey: string, next: HostShutdown | null) {
    const copy = { ...byHost };
    if (next) copy[hostKey] = next;
    else delete copy[hostKey];
    byHost = copy;
    const timer = timers.get(hostKey);
    if (timer) { clearTimeout(timer); timers.delete(hostKey); }
    if (next?.state === 'proceeding') {
      timers.set(hostKey, setTimeout(() => {
        timers.delete(hostKey);
        if (byHost[hostKey]?.id === next.id) { set(hostKey, null); flushSync(); }
      }, PROCEEDING_SHOWN_MS));
    }
  }

  function pending(p: Stamped & Record<string, unknown>) {
    const where = stamp(p);
    const plan = parseShutdownPlan(p, Date.now());
    if (!where || !plan) return;
    const prior = byHost[where.hostKey];
    set(where.hostKey, {
      ...plan,
      ...where,
      busy: prior?.id === plan.id ? prior.busy : null,
      error: null
    });
    flushSync();
  }

  function ended(p: Stamped & { id?: string }) {
    const where = stamp(p);
    if (!where) return;
    const prior = byHost[where.hostKey];
    if (!prior || (typeof p.id === 'string' && prior.id !== p.id)) return;
    set(where.hostKey, null);
    flushSync();
  }

  function proceeding(p: Stamped & { id?: string }) {
    const where = stamp(p);
    if (!where) return;
    const prior = byHost[where.hostKey];
    if (!prior || (typeof p.id === 'string' && prior.id !== p.id)) return;
    set(where.hostKey, { ...prior, state: 'proceeding', busy: null, error: null });
    flushSync();
  }

  /** A window that connects while a plan is already pending (started elsewhere, or before a reload) still shows it. */
  async function learn(sessionId: string) {
    const outcome = await tryRequest<{ plan?: unknown }>('shutdown:status', { sessionId });
    // A daemon that predates shutdown plans refuses the method: it simply has none.
    if (!outcome.ok || !outcome.value?.plan) return;
    pending({ ...(outcome.value.plan as Record<string, unknown>), sessionId });
  }

  async function choose(hostKey: string, choice: ShutdownChoice): Promise<void> {
    const alert = byHost[hostKey];
    if (!alert || alert.busy) return;
    set(hostKey, { ...alert, busy: choice, error: null });
    flushSync();
    const outcome = choice === 'cancel'
      ? await tryRequest('shutdown:cancel', { sessionId: alert.sessionId, id: alert.id })
      : await tryRequest('shutdown:announce', {
          sessionId: alert.sessionId,
          action: alert.action,
          reason: alert.reason,
          // "When idle" has no deadline: the daemon waits for no terminal to be working or waiting for input.
          ...(choice === 'now' ? { immediately: true } : { untilIdle: true })
        });
    const now = byHost[hostKey];
    if (!now || now.id !== alert.id) return;
    // The daemon's `sm:shutdown-*` frames carry the new state; this only reports a refusal.
    set(hostKey, { ...now, busy: null, error: outcome.ok ? null : outcome.error.message });
    flushSync();
  }

  return {
    /** Every host with a shutdown pending (or just proceeding), oldest host key first. */
    get alerts(): HostShutdown[] {
      return Object.values(byHost).sort((a, b) => a.hostKey.localeCompare(b.hostKey));
    },
    get(hostKey: string): HostShutdown | undefined {
      return byHost[hostKey];
    },
    choose,
    learn,
    start() {
      if (unsubs.length) return;
      unsubs.push(
        on<Stamped & Record<string, unknown>>('sm:shutdown-pending', pending),
        on<Stamped & { id?: string }>('sm:shutdown-cancelled', ended),
        on<Stamped & { id?: string }>('sm:shutdown-proceeding', proceeding),
        // The daemon is gone: whatever it was waiting on is over.
        on<Stamped>('sm:daemon-stopped', (p) => ended(p)),
        on<{ sessionManagerId?: string; connectionKey?: string | null }>('sm:connected', (p) => {
          if (!p.sessionManagerId) return;
          hostOfManager.set(p.sessionManagerId, hostOf(p.connectionKey));
          void learn(p.sessionManagerId);
        })
      );
    },
    stop() {
      for (const u of unsubs.splice(0)) u();
    },
    /** Test seam. */
    reset() {
      byHost = {};
      hostOfManager.clear();
      for (const t of timers.values()) clearTimeout(t);
      timers.clear();
    }
  };
}

export const shutdownAlerts = createShutdownAlertStore();
shutdownAlerts.start();
