/**
 * The host-level alert for a session server about to stop or be replaced.
 *
 * The daemon owns the decision (`ShutdownPlanner`): it warned every terminal on the host, holds the deadline, and
 * says which terminals are still working. This store keeps what the window was told per host
 * (`sm:shutdown-pending`, repeated when a terminal's readiness changes; `sm:shutdown-cancelled`;
 * `sm:shutdown-proceeding`) and passes the user's three choices back — Replace now (the daemon proceeds), Replace when
 * all idle (it waits for every terminal to be idle or waiting on you, or the deadline), Cancel. It raises no attention
 * per terminal: one alert for the host, shown by `ShutdownAlertBar`.
 *
 * **An alert is the live state of ONE daemon's plan, and goes when that plan ends — whichever way it ends.** A plan lives
 * only in its daemon's memory (`ShutdownPlanner`; nothing persists it), so any proof that a different daemon now answers
 * for the host is proof the plan is over: `connection:daemonRestarted`, `sm:retired` (a manager gone with its replaced
 * daemon), an `sm:connected` stamped with another instance, and above all the daemon's own `shutdown:status` asked on
 * every connect — "no plan" from the daemon that answers for the host ends an alert that was there before the question.
 * Frames are applied monotonically per plan: a plan seen proceeding never goes back to pending, and a plan that ended is
 * never revived by a late frame. Before this, a replace that found every terminal idle sent pending and proceeding 5ms
 * apart, they could arrive either way round, the daemon was then replaced and said nothing more — and the alert sat at
 * "will be replaced now" with its three buttons for as long as the window lived.
 */
import { flushSync } from 'svelte';
import { on } from './messages';
import { tryRequest } from './rpc';
import { sessionManagerStore } from './session-manager.svelte';
import { hostLinks, hostKeyOfRoute } from './host-links.svelte';
import { parseShutdownPlan, type ShutdownPlan } from '$lib/utils/shutdown-alert';

export type ShutdownChoice = 'now' | 'idle' | 'cancel' | 'goOn';

export interface HostShutdown extends ShutdownPlan {
  hostKey: string;
  /** A session manager on the host: the daemon is addressed through it. */
  sessionId: string;
  /** The choice that has been sent and not yet answered. */
  busy: ShutdownChoice | null;
  /** The last choice's failure, in words. */
  error: string | null;
  /** The unsaved shells the user chose to wait for (`keepTrying`). One more of them asks again. */
  waitsFor: string[];
  /** When the window last heard about this plan, in the store's own order (`learn` compares against it). */
  seq: number;
}

/** A proceeding plan is forgotten after this: the stop either took the host down or did not. */
export const PROCEEDING_SHOWN_MS = 30_000;

/** Ended plan ids remembered, so a late frame of one cannot bring it back. Ids are per plan; old ones age out. */
export const MAX_ENDED_PLANS = 64;

type Stamped = { sessionId?: string; sessionManagerId?: string };

const hostOf = (key: string | null | undefined) => key || 'local';

function createShutdownAlertStore() {
  let byHost = $state<Record<string, HostShutdown>>({});
  const unsubs: Array<() => void> = [];
  const timers = new Map<string, ReturnType<typeof setTimeout>>();
  // Which host a session manager is on, learned from its own `sm:connected` (the model may not be stored yet).
  const hostOfManager = new Map<string, string>();
  // Managers retired with a replaced daemon: never addressed again (the backend refuses them anyway).
  const retired = new Set<string>();
  // Plans that are over (cancelled, proceeded and forgotten, or found gone), and plans seen proceeding: a frame that
  // arrives after either is not news. Bounded; insertion order is age.
  const ended = new Set<string>();
  const proceeded = new Set<string>();
  let seq = 0;

  function remember(set: Set<string>, id: string) {
    set.delete(id);
    set.add(id);
    while (set.size > MAX_ENDED_PLANS) {
      const oldest = set.values().next().value;
      if (oldest === undefined) break;
      set.delete(oldest);
    }
  }

  function stamp(p: Stamped): { hostKey: string; sessionId: string } | null {
    const sessionId = p.sessionId ?? p.sessionManagerId;
    if (!sessionId) return null;
    const known = hostOfManager.get(sessionId);
    if (known) return { hostKey: known, sessionId };
    // A manager nothing has placed on a host cannot be shown as a host's alert.
    const hostKey = hostKeyOfRoute(sessionId);
    return hostKey ? { hostKey, sessionId } : null;
  }

  /** The route to the host's daemon: the host's link, else a live manager there, the alert's own unless it was retired. */
  function addressFor(alert: HostShutdown): string | null {
    const link = hostLinks.get(alert.hostKey);
    if (link) return link.sessionManagerId;
    if (!retired.has(alert.sessionId)) return alert.sessionId;
    let latest: string | null = null;
    for (const [id, host] of hostOfManager) if (host === alert.hostKey && !retired.has(id)) latest = id;
    return latest;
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
        if (byHost[hostKey]?.id === next.id) { end(hostKey); flushSync(); }
      }, PROCEEDING_SHOWN_MS));
    }
  }

  /** The host's plan is over: the alert goes, and its id is not shown again. */
  function end(hostKey: string) {
    const prior = byHost[hostKey];
    if (!prior) return;
    remember(ended, prior.id);
    set(hostKey, null);
  }

  function pending(p: Stamped & Record<string, unknown>, fallbackInstance: string | null = null) {
    const where = stamp(p);
    const parsed = parseShutdownPlan(p, Date.now());
    if (!where || !parsed || ended.has(parsed.id)) return;
    const plan = { ...parsed, instanceId: parsed.instanceId ?? fallbackInstance };
    const prior = byHost[where.hostKey];
    const same = prior?.id === plan.id;
    // Monotonic: a plan already seen proceeding stays proceeding (a pending frame that lost the race is old news).
    const state = (same && prior.state === 'proceeding') || proceeded.has(plan.id) ? 'proceeding' : plan.state;
    // Keep the proceeding timer running from when it began, not from each late frame.
    if (same && prior.state === 'proceeding' && state === 'proceeding') return;
    set(where.hostKey, {
      ...plan,
      ...where,
      state,
      busy: same ? prior.busy : null,
      error: null,
      waitsFor: same ? prior.waitsFor : [],
      seq: ++seq
    });
    flushSync();
  }

  function cancelled(p: Stamped & { id?: string }) {
    if (typeof p.id === 'string') remember(ended, p.id);
    const where = stamp(p);
    if (!where) return;
    const prior = byHost[where.hostKey];
    if (!prior || (typeof p.id === 'string' && prior.id !== p.id)) return;
    end(where.hostKey);
    flushSync();
  }

  function proceeding(p: Stamped & { id?: string }) {
    // Remembered even with nothing shown: the pending frame it raced may still be on its way.
    if (typeof p.id === 'string') remember(proceeded, p.id);
    const where = stamp(p);
    if (!where) return;
    const prior = byHost[where.hostKey];
    if (!prior || (typeof p.id === 'string' && prior.id !== p.id)) return;
    if (prior.state === 'proceeding') return;
    set(where.hostKey, { ...prior, state: 'proceeding', busy: null, error: null, seq: ++seq });
    flushSync();
  }

  /**
   * Another daemon answers for the host: whatever plan the alert shows is gone with the one that held it. An alert
   * already stamped with the daemon that answers now is kept (that daemon's own plan).
   */
  function daemonIs(hostKey: string, instanceId: string | null | undefined) {
    const alert = byHost[hostKey];
    if (!alert || !instanceId || alert.instanceId === instanceId) return;
    end(hostKey);
    flushSync();
  }

  /**
   * Asks the host's daemon for its plan on every connect. It answers for the host as it is now, so it both shows a plan
   * the window missed (started elsewhere, or before a reload) and ENDS one the window still shows that is gone: "no
   * plan" from the daemon ends an alert the window held before it asked.
   */
  async function learn(sessionId: string) {
    const host = hostOfManager.get(sessionId);
    const asked = seq;
    const outcome = await tryRequest<{ plan?: unknown; instanceId?: string }>('shutdown:status', { sessionId });
    // A daemon that predates shutdown plans refuses the method: it has none, and proves nothing about another daemon's.
    if (!outcome.ok) return;
    const instance = typeof outcome.value?.instanceId === 'string' ? outcome.value.instanceId : null;
    if (outcome.value?.plan) {
      pending({ ...(outcome.value.plan as Record<string, unknown>), sessionId }, instance);
      // The daemon's plan replaced whatever the alert held for this host, or it is the same plan.
      return;
    }
    if (!host) return;
    const alert = byHost[host];
    if (!alert) return;
    const otherDaemon = !!instance && !!alert.instanceId && alert.instanceId !== instance;
    if (otherDaemon || alert.seq <= asked) {
      end(host);
      flushSync();
    }
  }

  /**
   * "Keep older server" goes the way of the button on the host's own row: the window remembers it, so the next connection does not
   * start the upgrade again, and tells the host's daemon, also one that is away, once it is back. False where the window has no such
   * connection (this computer's own daemon): the daemon is asked to cancel the plan, as for a stop.
   */
  async function keepOlderServer(connectionKey: string, planId: string): Promise<boolean> {
    const outcome = await tryRequest<{ cancelled?: boolean }>('connection:cancelReplace', { connectionKey, planId });
    return outcome.ok && outcome.value?.cancelled === true;
  }

  async function choose(hostKey: string, choice: ShutdownChoice): Promise<void> {
    let alert = byHost[hostKey];
    if (!alert || alert.busy) return;
    if (choice === 'cancel' && alert.action === 'replace') {
      set(hostKey, { ...alert, busy: choice, error: null });
      flushSync();
      const kept = await keepOlderServer(hostKey, alert.id);
      const now = byHost[hostKey];
      if (!now || now.id !== alert.id) return;
      if (kept || now.state === 'proceeding') {
        // The alert stays until the plan has ended: the daemon says so, or its answer after a reconnect does.
        if (now.busy) { set(hostKey, { ...now, busy: null }); flushSync(); }
        return;
      }
      alert = now;
    }
    const sessionId = addressFor(alert);
    if (!sessionId) {
      // Nothing on the host is left to ask: the daemon that held the plan is gone with every manager on it.
      end(hostKey);
      flushSync();
      return;
    }
    set(hostKey, { ...alert, busy: choice, error: null });
    flushSync();
    const outcome = choice === 'cancel'
      ? await tryRequest('shutdown:cancel', { sessionId, id: alert.id })
      : choice === 'goOn'
      // Only the shells the user read about: the daemon asks again for any other.
      ? await tryRequest('shutdown:goOn', { sessionId, id: alert.id, processIds: alert.unsaved.map((t) => t.processId) })
      : await tryRequest('shutdown:announce', {
          sessionId,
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

  /** "Keep trying": the daemon tries again to save by itself, so nothing is sent; the alert only stops asking. */
  function keepTrying(hostKey: string) {
    const alert = byHost[hostKey];
    if (!alert) return;
    set(hostKey, { ...alert, waitsFor: alert.unsaved.map((t) => t.processId) });
    flushSync();
  }

  /** The page no longer holds this manager. A host left with none is not one this window can show a plan for. */
  function forgetManager(sessionManagerId: string) {
    const host = hostOfManager.get(sessionManagerId);
    hostOfManager.delete(sessionManagerId);
    if (!host || !byHost[host] || hostLinks.get(host)) return;
    for (const [id, h] of hostOfManager) if (h === host && !retired.has(id)) return;
    const others = typeof sessionManagerStore.managersOn === 'function' ? sessionManagerStore.managersOn(host) : [];
    if (others.some((m) => m.id !== sessionManagerId && !retired.has(m.id))) return;
    end(host);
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
    keepTrying,
    learn,
    start() {
      if (unsubs.length) return;
      unsubs.push(
        on<Stamped & Record<string, unknown>>('sm:shutdown-pending', (p) => pending(p)),
        on<Stamped & { id?: string }>('sm:shutdown-cancelled', cancelled),
        on<Stamped & { id?: string }>('sm:shutdown-proceeding', proceeding),
        // The daemon is gone: whatever it was waiting on is over.
        on<Stamped>('sm:daemon-stopped', (p) => {
          const where = stamp(p);
          if (where && byHost[where.hostKey]) { end(where.hostKey); flushSync(); }
        }),
        on<{ sessionManagerId?: string; connectionKey?: string | null; daemonInstanceId?: string }>('sm:connected', (p) => {
          if (!p.sessionManagerId) return;
          const host = hostOf(p.connectionKey);
          hostOfManager.set(p.sessionManagerId, host);
          retired.delete(p.sessionManagerId);
          daemonIs(host, p.daemonInstanceId);
          void learn(p.sessionManagerId);
        }),
        // A host with no tab here has a plan too, and one with a tab is asked again after its connection was replaced.
        hostLinks.onLinked((l) => {
          hostOfManager.set(l.sessionManagerId, l.connectionKey);
          void learn(l.sessionManagerId);
        }),
        hostLinks.onGone((_hostKey, routeId) => forgetManager(routeId)),
        // The host came back on a different daemon (a reconnect after the installer, a crash, a replace).
        on<{ connectionKey?: string; daemonInstanceId?: string }>('connection:daemonRestarted', (p) => {
          if (p.connectionKey) daemonIs(hostOf(p.connectionKey), p.daemonInstanceId);
        }),
        // A live upgrade replaced it: a plan the old daemon announced ended with it, as after a restart.
        on<{ connectionKey?: string; daemonInstanceId?: string }>('connection:daemonUpgraded', (p) => {
          if (p.connectionKey) daemonIs(hostOf(p.connectionKey), p.daemonInstanceId);
        }),
        // A manager died with its replaced daemon: a plan that daemon held died with it.
        on<{ sessionManagerId?: string; connectionKey?: string | null; previousDaemonInstanceId?: string }>('sm:retired', (p) => {
          if (!p.sessionManagerId) return;
          retired.add(p.sessionManagerId);
          const host = hostOfManager.get(p.sessionManagerId) ?? (p.connectionKey ? hostOf(p.connectionKey) : null);
          hostOfManager.delete(p.sessionManagerId);
          const alert = host ? byHost[host] : undefined;
          if (!host || !alert) return;
          const fromThatDaemon = alert.instanceId
            ? alert.instanceId === p.previousDaemonInstanceId
            : alert.sessionId === p.sessionManagerId;
          if (fromThatDaemon) { end(host); flushSync(); }
        }),
        on<{ sessionManagerId?: string }>('sm:disconnected', (p) => {
          if (p?.sessionManagerId) forgetManager(p.sessionManagerId);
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
      retired.clear();
      ended.clear();
      proceeded.clear();
      seq = 0;
      for (const t of timers.values()) clearTimeout(t);
      timers.clear();
    }
  };
}

export const shutdownAlerts = createShutdownAlertStore();
shutdownAlerts.start();
