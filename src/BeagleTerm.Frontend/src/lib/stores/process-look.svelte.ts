/**
 * What the user is looking at, reported to each host's daemon as a FACT (`process:look` →
 * `process.look`): the terminals the foreground pane of the active desktop shows, while the window has
 * focus — the same "the user LOOKS" the attention store clears on. The daemon times the dwell and decides
 * what a look reads (`InboxRule`, `InboxFollow`): an update notice or a finished turn of a terminal looked
 * at for long enough is read; an action notice or a question is never cleared by a glance. Nothing here
 * decides; every window hears the outcome through the stores the daemon already broadcasts.
 *
 * A look is a lease: repeated every `LOOK_HEARTBEAT_MS` while it lasts, ended with an empty list when it
 * stops, so a page that disappears without saying so stops counting as looking within the daemon's lease.
 * `viewer` names this page (one backend may serve several over one daemon connection); `seq` orders its
 * reports, so two that cross cannot leave a stale look behind.
 */
import { untrack } from 'svelte';
import { tryRequest } from './rpc';
import { desktopStore } from './desktop.svelte';

export const LOOK_HEARTBEAT_MS = 5_000;
/** The daemon holds at most this many terminals per look (`InboxFollow.MaxProcessesPerLook`). */
export const MAX_LOOK_PROCESSES = 8;

export interface LookTarget {
  processId: string;
  /** The session manager whose host runs it: where the look is sent. */
  sessionManagerId: string;
}

export interface LookPayload {
  viewer: string;
  seq: number;
  processIds: string[];
}

export interface LookReporterDeps {
  send(sessionManagerId: string, payload: LookPayload): void;
  viewer: string;
  setInterval?: (fn: () => void, ms: number) => unknown;
  clearInterval?: (handle: unknown) => void;
}

/** Groups what is looked at by host, at most `MAX_LOOK_PROCESSES` each. */
function byHost(targets: readonly LookTarget[]): Map<string, string[]> {
  const out = new Map<string, string[]>();
  for (const t of targets) {
    const ids = out.get(t.sessionManagerId) ?? [];
    if (!ids.includes(t.processId) && ids.length < MAX_LOOK_PROCESSES) ids.push(t.processId);
    out.set(t.sessionManagerId, ids);
  }
  return out;
}

const same = (a: readonly string[] | undefined, b: readonly string[] | undefined) =>
  (a?.length ?? 0) === (b?.length ?? 0) && (a ?? []).every((x) => b?.includes(x));

export function createLookReporter(deps: LookReporterDeps) {
  const every = deps.setInterval ?? ((fn: () => void, ms: number) => globalThis.setInterval(fn, ms));
  const stopEvery = deps.clearInterval ?? ((h: unknown) => globalThis.clearInterval(h as ReturnType<typeof setInterval>));
  let seq = 0;
  /** Host (session manager) → the terminals last reported there; absent: none. */
  let shown = new Map<string, string[]>();
  let timer: unknown = null;

  function report(sm: string, processIds: string[]) {
    deps.send(sm, { viewer: deps.viewer, seq: ++seq, processIds });
  }

  const api = {
    /** What is looked at now. Reports only the hosts whose set changed; an emptied host gets an empty list. */
    set(targets: readonly LookTarget[]) {
      const next = byHost(targets);
      for (const [sm, ids] of next) if (!same(shown.get(sm), ids)) report(sm, ids);
      for (const sm of shown.keys()) if (!next.has(sm)) report(sm, []);
      shown = next;
      if (shown.size > 0 && timer === null) timer = every(() => api.beat(), LOOK_HEARTBEAT_MS);
      else if (shown.size === 0 && timer !== null) {
        stopEvery(timer);
        timer = null;
      }
    },
    /** Repeats every look that lasts (the daemon's lease). */
    beat() {
      for (const [sm, ids] of shown) report(sm, ids);
    },
    /** Ends every look (the page is going). */
    stop() {
      api.set([]);
    },
    /** Test seam. */
    get shown(): ReadonlyMap<string, string[]> {
      return shown;
    }
  };
  return api;
}

/** What this page shows the user now: the active desktop's foreground pane's terminals, when the window has focus. */
export function currentLookTargets(windowFocused: boolean): LookTarget[] {
  if (!windowFocused) return [];
  const desktopId = desktopStore.activeDesktopId;
  if (!desktopId) return [];
  const foreground = desktopStore.desktops.find((d) => d.id === desktopId)?.foregroundProcessId;
  if (!foreground) return [];
  return desktopStore.daemonProcessesInPane(desktopId, foreground).flatMap((processId) => {
    const sessionManagerId = desktopStore.sessionManagerOfSource(processId);
    return sessionManagerId ? [{ processId, sessionManagerId }] : [];
  });
}

const newViewer = () =>
  typeof crypto !== 'undefined' && 'randomUUID' in crypto ? crypto.randomUUID() : `v-${Date.now().toString(36)}-${Math.random().toString(36).slice(2)}`;

/**
 * Starts reporting this page's look. Reacts to the active desktop, its foreground pane and what that pane
 * shows; window focus comes from `focus` / `blur` / `visibilitychange`. Returns the stop.
 */
export function startProcessLook(): () => void {
  const reporter = createLookReporter({
    viewer: newViewer(),
    send: (sessionManagerId, payload) => {
      void tryRequest('process:look', { sessionManagerId, ...payload });
    }
  });
  let focused = $state(typeof document !== 'undefined' && document.hasFocus() && document.visibilityState !== 'hidden');
  const onFocus = () => { focused = document.hasFocus() && document.visibilityState !== 'hidden'; };
  const onHide = () => reporter.stop();
  window.addEventListener('focus', onFocus);
  window.addEventListener('blur', onFocus);
  document.addEventListener('visibilitychange', onFocus);
  window.addEventListener('pagehide', onHide);
  const stopEffect = $effect.root(() => {
    $effect(() => {
      const targets = currentLookTargets(focused);
      untrack(() => reporter.set(targets));
    });
  });
  return () => {
    stopEffect();
    window.removeEventListener('focus', onFocus);
    window.removeEventListener('blur', onFocus);
    document.removeEventListener('visibilitychange', onFocus);
    window.removeEventListener('pagehide', onHide);
    reporter.stop();
  };
}
