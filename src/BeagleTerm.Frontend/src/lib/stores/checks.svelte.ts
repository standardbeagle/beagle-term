/**
 * Checks (docs/features/checks.md): the build/test/lint runs each connected host's daemon recognised.
 *
 * A mirror, never an owner: the daemon decides that a command is a check, what its output means and
 * when it ended; this store holds what it said (`check:list` on connect, then `check:changed`) so the
 * Checks panel, the block chip and the dock card's summary can render it. A failed run raises the
 * desktop's attention — the attention store already refuses to flash a desktop the user is looking at.
 */
import { flushSync } from 'svelte';
import { on } from './messages';
import { tryRequest } from './rpc';
import { hostLinks, hostKeyOfRoute } from './host-links.svelte';
import { attentionStore } from './attention.svelte';
import { compactSummary, failureHeadline, countsLabel, parseCheckRun, samePath, type CheckRun } from '$lib/utils/checks';

interface ListResult { runs?: unknown[]; sessionManagerId?: string }
interface ChangedPayload { sessionManagerId?: string; sessionId?: string; phase?: string; run?: unknown }

/** Where a failed run raises attention: the desktop showing its terminal. Injected (desktop store). */
export interface CheckDesktopResolver {
  desktopFor(run: CheckRun): { desktopId: string; desktopName?: string } | null;
}

/** Runs kept per host: the daemon keeps its own bounded history; the window needs only the recent. */
const MAX_RUNS = 200;

function createChecksStore() {
  let byId = $state<Record<string, CheckRun>>({});
  let unsubs: Array<() => void> = [];
  let resolver: CheckDesktopResolver | null = null;
  // Which daemon process a terminal block ran: the block's live id is gone once it exits, and its chip
  // still names the run. A store, not the component (it is remade on every desktop switch). Bounded.
  const blockProcess = new Map<string, string>();

  function put(run: CheckRun): void {
    byId = { ...byId, [run.id]: run };
    const ids = Object.keys(byId);
    if (ids.length > MAX_RUNS) {
      const oldest = Object.values(byId).filter((r) => r.state !== 'running')
        .sort((a, b) => Date.parse(a.startedAt) - Date.parse(b.startedAt))
        .slice(0, ids.length - MAX_RUNS);
      if (oldest.length) {
        const next = { ...byId };
        for (const r of oldest) delete next[r.id];
        byId = next;
      }
    }
  }

  function replaceHost(host: string, list: unknown[]): void {
    const next: Record<string, CheckRun> = {};
    for (const [k, v] of Object.entries(byId)) if (v.hostSessionManagerId !== host) next[k] = v;
    byId = next;
    for (const raw of list) {
      const run = parseCheckRun(raw);
      if (run) put({ ...run, hostSessionManagerId: run.id in byId ? byId[run.id].hostSessionManagerId : host });
    }
    flushSync();
  }

  function forgetHost(host: string): void {
    if (!Object.values(byId).some((r) => r.hostSessionManagerId === host)) return;
    const next: Record<string, CheckRun> = {};
    for (const [k, v] of Object.entries(byId)) if (v.hostSessionManagerId !== host) next[k] = v;
    byId = next;
    flushSync();
  }

  function changed(p: ChangedPayload): void {
    const run = parseCheckRun(p?.run);
    if (!run) return;
    const prior = byId[run.id];
    const host = prior?.hostSessionManagerId ?? p.sessionId ?? p.sessionManagerId;
    put({ ...run, hostSessionManagerId: host });
    flushSync();
    if (run.state === 'failed' && prior?.state !== 'failed' && !run.recovered) raiseFailure(run);
  }

  function raiseFailure(run: CheckRun): void {
    const at = resolver?.desktopFor(run);
    if (!at) return;
    attentionStore.request(at.desktopId, `check:${run.kind}:${run.tool}`, `${failureHeadline(run)}: ${countsLabel(run)}`, {
      durable: false,
      kind: 'finished',
      desktopName: at.desktopName
    });
  }

  async function refresh(sessionManagerId: string): Promise<void> {
    const outcome = await tryRequest<ListResult>('check:list', { sessionManagerId });
    // An older daemon has no checks: nothing to show, not an error.
    if (outcome.ok) replaceHost(sessionManagerId, outcome.value.runs ?? []);
  }

  const all = (): CheckRun[] => Object.values(byId);

  return {
    get all(): CheckRun[] { return all(); },
    get(id: string): CheckRun | undefined { return byId[id]; },

    /** The runs in one repository on one host (the panel's binding), newest first. */
    forRepo(sessionManagerId: string | null | undefined, repoPath: string | null | undefined): CheckRun[] {
      const host = hostKeyOfRoute(sessionManagerId);
      return all()
        .filter((r) => samePath(r.repoRoot ?? r.cwd, repoPath)
          && (!sessionManagerId || r.hostSessionManagerId === sessionManagerId || r.sessionManagerId === sessionManagerId
            || (host !== undefined && hostKeyOfRoute(r.hostSessionManagerId) === host)))
        .sort((a, b) => Date.parse(b.startedAt) - Date.parse(a.startedAt));
    },

    /** The run a terminal block is (by the daemon's process id behind it), newest first. */
    forProcess(daemonProcessId: string | null | undefined): CheckRun | undefined {
      if (!daemonProcessId) return undefined;
      return all().filter((r) => r.processId === daemonProcessId)
        .sort((a, b) => Date.parse(b.startedAt) - Date.parse(a.startedAt))[0];
    },

    /** The run behind a terminal block, by its live daemon process id or the one it last had. */
    forBlock(executionId: string, liveProcessId: string | null | undefined): CheckRun | undefined {
      if (liveProcessId && blockProcess.get(executionId) !== liveProcessId) {
        blockProcess.delete(executionId);
        blockProcess.set(executionId, liveProcessId);
        if (blockProcess.size > 500) blockProcess.delete(blockProcess.keys().next().value!);
      }
      return this.forProcess(liveProcessId ?? blockProcess.get(executionId));
    },

    /**
     * `build ✓ · test 2✗` for the runs a tab made — in its session manager(s), or as the daemon process(es)
     * it shows; '' when none.
     */
    summaryFor(sessionManagerIds: readonly (string | null | undefined)[],
      processIds: readonly (string | null | undefined)[] = []): string {
      const sms = new Set(sessionManagerIds.filter((x): x is string => !!x));
      const procs = new Set(processIds.filter((x): x is string => !!x));
      if (sms.size === 0 && procs.size === 0) return '';
      return compactSummary(all().filter((r) =>
        (r.sessionManagerId && sms.has(r.sessionManagerId)) || (r.processId && procs.has(r.processId))));
    },

    /** The full run (diagnostics included) from its host, when the mirror's copy may be stale. */
    async fetch(run: CheckRun): Promise<CheckRun | null> {
      const outcome = await tryRequest<{ run?: unknown }>('check:get', {
        sessionManagerId: run.hostSessionManagerId ?? run.sessionManagerId, id: run.id
      });
      const fresh = outcome.ok ? parseCheckRun(outcome.value.run) : null;
      if (fresh) put({ ...fresh, hostSessionManagerId: run.hostSessionManagerId });
      return fresh;
    },

    setDesktopResolver(r: CheckDesktopResolver | null): void { resolver = r; },
    refresh,
    changed,
    start(): void {
      if (unsubs.length) return;
      unsubs = [
        on<ChangedPayload>('check:changed', changed),
        hostLinks.onLinked((l) => void refresh(l.sessionManagerId)),
        hostLinks.onGone((_hostKey, routeId) => forgetHost(routeId))
      ];
    },
    stop(): void {
      for (const u of unsubs) u();
      unsubs = [];
    },
    /** Test seam. */
    reset(): void {
      byId = {};
      resolver = null;
      blockProcess.clear();
    }
  };
}

export const checksStore = createChecksStore();
// After the importing module graph has finished evaluating: a test's hoisted `messages` mock may read
// state its own module has not initialised yet at import time.
queueMicrotask(() => checksStore.start());
