/**
 * UI actions (docs/features/ui-actions.md): every connected host's actions, as its daemon holds them, and the runs
 * this window started.
 *
 * A mirror, never an owner. Each host's daemon keeps the actions its terminals registered, the installed ones and the
 * bundled ones; this store holds what it said (`action:list` when the host links, then `action:changed`, which always
 * carries the host's whole list — replaced, never merged). Whether an action applies to a folder is the daemon's call
 * too: a folder menu asks `action:list {target, path}` as it opens and offers what the answer did not rule out
 * (cached briefly, like Serve's answer). A daemon that predates actions answers `unsupported`: no actions there.
 *
 * Choosing one sends `action:run` with the facts of where it was chosen; the daemon runs it on that host. What it
 * reports (`action:resulted`, to this window only) is shown as a toast; a terminal it opens arrives as a
 * `desktop:placeRequested` like any other. The runs are kept for a moment so a question one asks opens at once.
 */
import { flushSync } from 'svelte';
import { on } from './messages';
import { tryRequest } from './rpc';
import { hostKeyOfRoute, hostLinks } from './host-links.svelte';
import { notificationStore } from './notifications.svelte';
import {
  actionsFor, parseRunState, parseUiActions, RUN_QUESTION_WINDOW_MS, toastsForRun,
  type StartedRun, type UiAction, type UiActionContext, type UiActionTarget
} from '$lib/utils/ui-actions';

interface ListResult { sessionManagerId?: string; daemonInstanceId?: string; actions?: unknown; context?: unknown }
interface ChangedPayload { sessionManagerId?: string; sessionId?: string; daemonInstanceId?: string; actions?: unknown }
interface ResultedPayload { sessionManagerId?: string; daemonInstanceId?: string; run?: unknown }
interface RunResult { sessionManagerId?: string; runId?: string; processId?: string; context?: unknown }

interface HostEntry {
  hostKey: string;
  daemonInstanceId: string;
  /** The route the host was last heard through: what its actions are asked and run through. */
  sessionManagerId: string;
  actions: UiAction[];
}

export type PlaceAnswer =
  | { status: 'loading' }
  | { status: 'ready'; actions: UiAction[]; at: number }
  | { status: 'error'; at: number };

/** How long a folder's answer is reused before a menu asks again. */
export const ACTION_PLACE_FRESH_MS = 4_000;

export interface UiActionsDeps {
  /** The host a route is on (`local`, or its connection key); null for one this window does not know. */
  hostOf(sessionManagerId: string): string | null;
  now(): number;
}

export interface ActionPlace {
  /** The route to the host: a session manager there, or its link. */
  sessionManagerId: string | null | undefined;
  target: UiActionTarget;
  /** The folder, for a folder, project or worktree; none for a host's menu (and the palette with no terminal). */
  path?: string | null;
}

function placeKey(hostKey: string, target: string, path: string): string {
  return `${hostKey}\u0000${target}\u0000${path}`;
}

function codeOf(error: { payload?: unknown }): string | undefined {
  const p = error.payload as { code?: unknown; data?: { code?: unknown } } | undefined;
  const code = p?.code ?? p?.data?.code;
  return typeof code === 'string' ? code : undefined;
}

function createUiActionsStore() {
  let hosts = $state<Record<string, HostEntry>>({});
  let answers = $state.raw<Map<string, PlaceAnswer>>(new Map());
  let runs = $state<StartedRun[]>([]);
  const inFlight = new Map<string, Promise<void>>();
  const shown = new Set<string>();
  /** Hosts whose daemon predates actions: never asked about a folder until a newer one links. */
  const unsupported = new Set<string>();
  let unsubs: Array<() => void> = [];
  const liveDeps: UiActionsDeps = { hostOf: (sm) => hostKeyOfRoute(sm) ?? null, now: () => Date.now() };
  let deps: UiActionsDeps = liveDeps;

  const hostKeyOf = (sm: string) => deps.hostOf(sm) ?? sm;

  function put(sessionManagerId: string, daemonInstanceId: string, raw: unknown): void {
    const hostKey = hostKeyOf(sessionManagerId);
    unsupported.delete(hostKey);
    hosts = { ...hosts, [hostKey]: { hostKey, daemonInstanceId, sessionManagerId, actions: parseUiActions(raw) } };
    // The list changed: what applied to a folder may not any more.
    dropAnswers(hostKey);
    flushSync();
  }

  function dropAnswers(hostKey: string): void {
    const prefix = `${hostKey}\u0000`;
    if (![...answers.keys()].some((k) => k.startsWith(prefix))) return;
    answers = new Map([...answers].filter(([k]) => !k.startsWith(prefix)));
  }

  function drop(hostKey: string): void {
    if (!hosts[hostKey]) return;
    const { [hostKey]: _gone, ...rest } = hosts;
    hosts = rest;
    dropAnswers(hostKey);
    flushSync();
  }

  function changed(p: ChangedPayload): void {
    const sm = p?.sessionManagerId ?? p?.sessionId;
    if (!sm || !p.daemonInstanceId) return;
    put(sm, p.daemonInstanceId, p.actions);
  }

  async function refresh(sessionManagerId: string): Promise<void> {
    const outcome = await tryRequest<ListResult>('action:list', { sessionManagerId });
    // A daemon that predates actions refuses (`unsupported`): it has none.
    if (!outcome.ok) {
      if (codeOf(outcome.error) === 'unsupported') {
        unsupported.add(hostKeyOf(sessionManagerId));
        drop(hostKeyOf(sessionManagerId));
      }
      return;
    }
    if (outcome.value.daemonInstanceId) put(sessionManagerId, outcome.value.daemonInstanceId, outcome.value.actions);
  }

  function hostFor(sessionManagerId: string | null | undefined): HostEntry | undefined {
    return sessionManagerId ? hosts[hostKeyOf(sessionManagerId)] : undefined;
  }

  /**
   * Whether a place has anything worth asking about: its host's list has an action for its target. A host not heard
   * from yet (not linked, or a daemon that predates actions) is not asked; its list arrives when it links.
   */
  function worthAsking(place: ActionPlace): boolean {
    if (!place.sessionManagerId || unsupported.has(hostKeyOf(place.sessionManagerId))) return false;
    return !!hostFor(place.sessionManagerId)?.actions.some((a) => a.targets.includes(place.target));
  }

  /**
   * Asks the host which of its actions apply to a folder, unless a fresh answer is held. Resolves when it is in. A place
   * with no path needs no asking: its actions are the host's list.
   */
  function ensure(place: ActionPlace, maxAgeMs = ACTION_PLACE_FRESH_MS): Promise<void> {
    const sm = place.sessionManagerId;
    if (!sm || !place.path || !worthAsking(place)) return Promise.resolve();
    const k = placeKey(hostKeyOf(sm), place.target, place.path);
    const pending = inFlight.get(k);
    if (pending) return pending;
    const held = answers.get(k);
    if (held && held.status !== 'loading' && deps.now() - held.at < maxAgeMs) return Promise.resolve();
    if (!held) answers = new Map(answers).set(k, { status: 'loading' });
    const run = tryRequest<ListResult>('action:list', { sessionManagerId: sm, target: place.target, path: place.path }).then((outcome) => {
      inFlight.delete(k);
      answers = new Map(answers).set(k, outcome.ok
        ? { status: 'ready', actions: parseUiActions(outcome.value.actions), at: deps.now() }
        : { status: 'error', at: deps.now() });
      flushSync();
    });
    inFlight.set(k, run);
    return run;
  }

  /**
   * The actions a place offers now. With a path, the daemon's answer for that folder (nothing until it is in: items join
   * the menu when the host answers); without one, the host's list. Reactive.
   */
  function at(place: ActionPlace): UiAction[] {
    const host = hostFor(place.sessionManagerId);
    if (!place.path) return host ? actionsFor(host.actions, place.target) : [];
    if (!place.sessionManagerId) return [];
    const answer = answers.get(placeKey(hostKeyOf(place.sessionManagerId), place.target, place.path));
    return answer?.status === 'ready' ? actionsFor(answer.actions, place.target) : [];
  }

  /** Runs an action on the place's host. A refusal is shown; resolves to the run's id, or null. */
  async function run(sessionManagerId: string, action: UiAction, context: UiActionContext): Promise<string | null> {
    const outcome = await tryRequest<RunResult>('action:run', { sessionManagerId, id: action.id, context });
    if (!outcome.ok) {
      notificationStore.showToast(`Could not run "${action.title}"`, outcome.error.message, 'error');
      return null;
    }
    const { runId, processId } = outcome.value;
    if (runId && processId) {
      const now = deps.now();
      runs = [...runs.filter((r) => !r.ended && now - r.startedAt <= RUN_QUESTION_WINDOW_MS), { runId, processId, startedAt: now, ended: false }];
      flushSync();
    }
    return runId ?? null;
  }

  function resulted(p: ResultedPayload): void {
    const r = parseRunState(p?.run);
    if (!r) return;
    for (const t of toastsForRun(r)) {
      if (shown.has(t.key)) continue;
      shown.add(t.key);
      notificationStore.showToast(t.title, t.message, t.severity);
    }
    if (r.state !== 'running' && runs.some((x) => x.runId === r.runId && !x.ended)) {
      runs = runs.map((x) => (x.runId === r.runId ? { ...x, ended: true } : x));
      flushSync();
    }
    // The ids of runs long finished need not be remembered for ever.
    if (shown.size > 512) shown.clear();
  }

  function connectionState(p: { connectionKey?: string; state?: string }): void {
    if (!p?.connectionKey) return;
    if (p.state === 'disconnected' || p.state === 'failed') drop(p.connectionKey);
  }

  return {
    /** Every host's list, by host key. Reactive. */
    get hosts(): Readonly<Record<string, HostEntry>> { return hosts; },
    /** The runs this window started that may still ask something. Reactive. */
    get runs(): readonly StartedRun[] { return runs; },
    /** The route to a host's daemon, as its actions were last heard through. */
    routeOf(hostKey: string): string | undefined { return hosts[hostKey]?.sessionManagerId; },
    setDeps(d: Partial<UiActionsDeps>): void { deps = { ...deps, ...d }; },
    refresh,
    changed,
    resulted,
    ensure,
    at,
    run,
    /** Removes an action the user may remove (an installed or bundled one). */
    async remove(sessionManagerId: string, action: UiAction): Promise<void> {
      const outcome = await tryRequest('action:remove', { sessionManagerId, id: action.id });
      if (!outcome.ok) notificationStore.showToast(`Could not remove "${action.title}"`, outcome.error.message, 'error');
    },
    start(): void {
      if (unsubs.length) return;
      unsubs = [
        on<ChangedPayload>('action:changed', changed),
        on<ResultedPayload>('action:resulted', resulted),
        // A connection that replaces one included: a daemon that restarted under it has another list.
        hostLinks.onLinked((l) => void refresh(l.sessionManagerId)),
        on<{ connectionKey?: string; state?: string }>('connection:stateChanged', connectionState),
        hostLinks.onGone((hostKey) => drop(hostKey))
      ];
    },
    stop(): void {
      for (const u of unsubs) u();
      unsubs = [];
    },
    /** Test seam. */
    reset(): void {
      hosts = {};
      answers = new Map();
      runs = [];
      inFlight.clear();
      shown.clear();
      unsupported.clear();
      deps = liveDeps;
    }
  };
}

export const uiActionsStore = createUiActionsStore();
// After the importing module graph has finished evaluating (a test's hoisted `messages` mock may not be ready yet).
queueMicrotask(() => uiActionsStore.start());
