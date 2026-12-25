/**
 * Terminals that are running but that no desktop shows: the dock's **Unplaced** section.
 *
 * "Background work never fully leaves the UI" (docs/design/process-model §2.5). A terminal can end
 * up with nowhere to be drawn and still be running: a tmux `split-window` made while no window held
 * the leader, a terminal started by `bctl` or a script, a pane left behind when its desktop was
 * shut down from another client. Each host's daemon DECIDES which of its terminals those are
 * (`process.unplaced`); this window passes the one fact the daemon cannot see — the daemon process
 * ids it is showing, which may sit on a desktop another host owns — and draws the answer.
 *
 * Asked of this computer and of every connected host when a daemon says something that can change
 * the list happened (`process:unplacedChanged`: a terminal started or ended, a desktop changed), on
 * demand, and on a poll while the window is visible — the fallback for a daemon without events. A host that cannot answer keeps its last answer: "could not ask" is not "has none".
 */
import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import { whileInUse } from './page-use';
import { pageVisibility } from './page-visibility.svelte';
import { on } from './messages';
import { connectedHosts, hostDesktopsStore } from './host-desktops.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { connectionStore } from './connection.svelte';
import { desktopStore } from './desktop.svelte';
import { collectPlaced, type UnplacedProcess } from '$lib/utils/unplaced';
import { readAttention, shownState, shownWhy, silenced } from '$lib/utils/ask-attention';
import { readWhy } from '$lib/utils/activity-why';

export { collectPlaced, unplacedLabel, type UnplacedProcess } from '$lib/utils/unplaced';

/** A host's answer. `uri` is null for this computer. */
export interface UnplacedHost {
  key: string;
  uri: string | null;
  label: string | null;
  processes: UnplacedProcess[];
  /** The daemon that answered, which runs these terminals. Absent from an older one. */
  daemonInstanceId?: string | null;
}

interface UnplacedReply {
  host?: string | null;
  status: 'ok' | 'unreachable' | 'unsupported';
  processes?: UnplacedProcess[] | null;
  daemonInstanceId?: string | null;
}

export const LOCAL_KEY = 'local';
export const UNPLACED_POLL_MS = 15_000;

/** Its state and line as every view shows them: a wait the user cleared or ignored asks for nothing. */
function asShown(p: UnplacedProcess): UnplacedProcess {
  const attention = readAttention(p.attention);
  if (!silenced(attention)) return p;
  return { ...p, state: shownState(p.state, attention), why: shownWhy(readWhy(p.why), attention) };
}

function createUnplacedStore() {
  let hosts = $state<Record<string, UnplacedHost>>({});
  let polling = 0;
  let stopPoll: (() => void) | undefined;
  let inFlight: Promise<void> | null = null;
  let again = false;
  let stopEvents: (() => void) | undefined;

  function hostsToAsk(): Array<{ key: string; uri: string | null; label: string | null }> {
    const remote = connectedHosts(
      sessionManagerStore.sessionManagers.values(),
      (key) => connectionStore.getConnectionState(key)?.state
    );
    return [{ key: LOCAL_KEY, uri: null, label: null }, ...remote];
  }

  async function askOne(host: { key: string; uri: string | null; label: string | null }, placed: string[]) {
    const outcome = await tryRequest<UnplacedReply>('process:unplaced', { host: host.uri, placed });
    if (!outcome.ok || outcome.value.status !== 'ok') return; // keep what it said last
    const processes = (Array.isArray(outcome.value.processes) ? outcome.value.processes : []).map(asShown);
    hosts = { ...hosts, [host.key]: { ...host, processes, daemonInstanceId: outcome.value.daemonInstanceId } };
    flushSync();
  }

  async function refreshNow(): Promise<void> {
    const asking = hostsToAsk();
    const placed = collectPlaced(
      desktopStore.desktops,
      Object.values(hostDesktopsStore.listings).flatMap((l) => l.desktops.map((d) => d.record)),
      desktopStore.inlineTerminalIds()
    );
    // A host no longer connected has nothing to offer: its terminals cannot be shown or ended from here.
    const keep = new Set(asking.map((h) => h.key));
    if (Object.keys(hosts).some((k) => !keep.has(k))) {
      hosts = Object.fromEntries(Object.entries(hosts).filter(([k]) => keep.has(k)));
      flushSync();
    }
    await Promise.all(asking.map((h) => askOne(h, placed)));
  }

  /** Asks every host now; a refresh already running is joined, not doubled. */
  function refresh(): Promise<void> {
    inFlight ??= refreshNow().finally(() => { inFlight = null; });
    return inFlight;
  }

  /**
   * A daemon said the list may have changed. Unlike {@link refresh} it never joins a refresh already
   * running — that one asked before the change — but runs once more after it.
   */
  function onChanged() {
    if (!pageVisibility.isVisible()) return; // asked on becoming visible
    if (!inFlight) { void refresh(); return; }
    if (again) return;
    again = true;
    void inFlight.then(() => { again = false; return refresh(); });
  }

  /** Drops a row at once (it was shown or ended here); the next answer confirms it. */
  function forget(processId: string) {
    let changed = false;
    const next: Record<string, UnplacedHost> = {};
    for (const [k, h] of Object.entries(hosts)) {
      const processes = h.processes.filter((p) => p.processId !== processId);
      changed ||= processes.length !== h.processes.length;
      next[k] = { ...h, processes };
    }
    if (changed) { hosts = next; flushSync(); }
  }

  function onVisible() {
    if (pageVisibility.isVisible()) void refresh();
  }

  /** Starts the poll; the returned function stops this caller's share of it. */
  function start(): () => void {
    if (polling++ === 0) {
      void refresh();
      stopPoll = whileInUse(onVisible, UNPLACED_POLL_MS);
      stopEvents = on('process:unplacedChanged', onChanged);
    }
    let stopped = false;
    return () => {
      if (stopped) return;
      stopped = true;
      if (--polling === 0) {
        stopPoll?.();
        stopPoll = undefined;
        stopEvents?.();
        stopEvents = undefined;
      }
    };
  }

  return {
    /** Hosts with at least one unplaced terminal, this computer first. */
    get hosts(): UnplacedHost[] {
      const all = Object.values(hosts).filter((h) => h.processes.length > 0);
      return all.sort((a, b) => (a.key === LOCAL_KEY ? -1 : b.key === LOCAL_KEY ? 1 : a.key.localeCompare(b.key)));
    },
    get count(): number {
      return Object.values(hosts).reduce((n, h) => n + h.processes.length, 0);
    },
    refresh,
    /** Something about them changed: asked again, after any refresh already running (it asked before the change). */
    changed: onChanged,
    forget,
    start,
    /** Test reset. */
    reset() {
      hosts = {};
    }
  };
}

export const unplacedStore = createUnplacedStore();
