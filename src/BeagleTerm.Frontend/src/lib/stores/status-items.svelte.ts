/**
 * Status-bar items (docs/features/status-items.md): every connected host's items, as its daemon holds them.
 *
 * A mirror, never an owner: each host's daemon keeps the items terminals pushed (`beaglectl status set`) and runs the
 * commands configured in Settings; this store holds what it said (`status:list` on connect, then `status:changed`,
 * which always carries the host's whole list) and tells each host which commands this window configured for it
 * (`status:configure`) when it connects and whenever Settings change. A host that is not connected is told nothing and
 * runs nothing.
 *
 * Keyed by daemon instance: two tabs on one host hear the same broadcast, and one copy is kept.
 */
import { flushSync } from 'svelte';
import { on } from './messages';
import { tryRequest } from './rpc';
import { onSessionManagerGone } from './session-manager-gone';
import { configureItemsFor, parseStatusItems, type HostedStatusItem, type StatusCommandSetting, type StatusItem } from '$lib/utils/status-items';

interface ListResult { sessionManagerId?: string; daemonInstanceId?: string; items?: unknown }
interface ChangedPayload { sessionManagerId?: string; daemonInstanceId?: string; items?: unknown }

interface HostEntry {
  daemonInstanceId: string;
  /** The session managers this daemon was heard through; the first live one addresses it. */
  sessionManagerIds: string[];
  items: StatusItem[];
}

/** What the store needs from the rest of the window. Injected so the store is testable on its own. */
export interface StatusItemsDeps {
  /** The host a session manager is on (`local`, or its connection key) and how to name it. */
  hostOf(sessionManagerId: string): { key: string; label: string } | null;
  /** Every connected session manager, one per host is enough. */
  connectedSessionManagers(): string[];
  /** The commands configured in Settings. */
  configured(): readonly StatusCommandSetting[];
}

function createStatusItemsStore() {
  let hosts = $state<Record<string, HostEntry>>({});
  let unsubs: Array<() => void> = [];
  let deps: StatusItemsDeps | null = null;

  function put(daemonInstanceId: string, sessionManagerId: string | undefined, raw: unknown): void {
    const prior = hosts[daemonInstanceId];
    const ids = prior?.sessionManagerIds ?? [];
    hosts = {
      ...hosts,
      [daemonInstanceId]: {
        daemonInstanceId,
        sessionManagerIds: sessionManagerId && !ids.includes(sessionManagerId) ? [...ids, sessionManagerId] : ids,
        items: parseStatusItems(raw)
      }
    };
    flushSync();
  }

  function changed(p: ChangedPayload): void {
    if (!p?.daemonInstanceId) return;
    put(p.daemonInstanceId, p.sessionManagerId, p.items);
  }

  function forget(sessionManagerId: string): void {
    let touched = false;
    const next: Record<string, HostEntry> = {};
    for (const [k, h] of Object.entries(hosts)) {
      if (!h.sessionManagerIds.includes(sessionManagerId)) { next[k] = h; continue; }
      touched = true;
      const rest = h.sessionManagerIds.filter((id) => id !== sessionManagerId);
      if (rest.length) next[k] = { ...h, sessionManagerIds: rest };
    }
    if (!touched) return;
    hosts = next;
    flushSync();
  }

  async function refresh(sessionManagerId: string): Promise<void> {
    const outcome = await tryRequest<ListResult>('status:list', { sessionManagerId });
    // An older daemon has no status items: nothing to show, not an error.
    if (outcome.ok && outcome.value.daemonInstanceId) put(outcome.value.daemonInstanceId, sessionManagerId, outcome.value.items);
  }

  /**
   * Tells `sessionManagerId`'s host the commands configured for it. Idempotent on the daemon (an unchanged command keeps
   * running), so it is sent on every connect and reconnect: a daemon that restarted, or a link that dropped, forgot them.
   */
  async function configure(sessionManagerId: string): Promise<void> {
    if (!deps) return;
    const host = deps.hostOf(sessionManagerId);
    if (!host) return;
    // An older daemon refuses (`unsupported`): it has no status items, and there is nothing to do about it.
    await tryRequest('status:configure', { sessionManagerId, items: configureItemsFor(deps.configured(), host.key) });
  }

  /** A host's link came back (a daemon that restarted under it forgot everything) or went (its items go). */
  function connectionState(p: { connectionKey?: string; state?: string }): void {
    if (!deps || !p.connectionKey) return;
    const on = deps.connectedSessionManagers().filter((sm) => deps?.hostOf(sm)?.key === p.connectionKey);
    if (p.state === 'connected') {
      if (on[0]) { void refresh(on[0]); void configure(on[0]); }
      return;
    }
    if (p.state !== 'disconnected' && p.state !== 'failed') return;
    const next: Record<string, HostEntry> = {};
    for (const [k, h] of Object.entries(hosts)) if (deps.hostOf(h.sessionManagerIds[0] ?? '')?.key !== p.connectionKey) next[k] = h;
    if (Object.keys(next).length === Object.keys(hosts).length) return;
    hosts = next;
    flushSync();
  }

  /** Settings changed: every connected host whose set changed is told its new set. */
  function configureAll(): void {
    if (!deps) return;
    const seen = new Set<string>();
    for (const sm of deps.connectedSessionManagers()) {
      const key = deps.hostOf(sm)?.key;
      if (!key || seen.has(key)) continue;
      seen.add(key);
      void configure(sm);
    }
  }

  const hostItems = (): HostedStatusItem[] => {
    const out: HostedStatusItem[] = [];
    const entries = Object.values(hosts);
    // This computer first, then the others in the order they were heard.
    entries.sort((a, b) => rank(a) - rank(b));
    for (const h of entries) {
      const sm = h.sessionManagerIds[0];
      const host = (sm && deps?.hostOf(sm)) || { key: sm ?? h.daemonInstanceId, label: 'host' };
      for (const item of h.items) {
        out.push({ ...item, uid: `${h.daemonInstanceId}:${item.id}`, sessionManagerId: sm, hostKey: host.key, hostLabel: host.label });
      }
    }
    return out;
  };
  const rank = (h: HostEntry) => (deps?.hostOf(h.sessionManagerIds[0] ?? '')?.key === 'local' ? 0 : 1);

  return {
    /** Every item on every connected host, this computer's first. Reactive. */
    get items(): HostedStatusItem[] { return hostItems(); },
    /** Whether items come from more than one host (the bar then names each item's host). */
    get manyHosts(): boolean { return new Set(hostItems().map((i) => i.hostKey)).size > 1; },
    setDeps(d: StatusItemsDeps | null): void { deps = d; },
    refresh,
    configure,
    configureAll,
    changed,
    /** A configured item was clicked: its daemon runs it again (and says `running` if one is going). */
    async rerun(item: HostedStatusItem): Promise<void> {
      await tryRequest('status:run', { sessionManagerId: item.sessionManagerId, id: item.id });
    },
    start(): void {
      if (unsubs.length) return;
      unsubs = [
        on<ChangedPayload>('status:changed', changed),
        on<{ sessionManagerId?: string }>('sm:connected', (p) => {
          if (!p.sessionManagerId) return;
          void refresh(p.sessionManagerId);
          void configure(p.sessionManagerId);
        }),
        on<{ connectionKey?: string; state?: string }>('connection:stateChanged', connectionState),
        onSessionManagerGone(forget)
      ];
    },
    stop(): void {
      for (const u of unsubs) u();
      unsubs = [];
    },
    /** Test seam. */
    reset(): void {
      hosts = {};
      deps = null;
    }
  };
}

export const statusItemsStore = createStatusItemsStore();
// After the importing module graph has finished evaluating (a test's hoisted `messages` mock may not be ready yet).
queueMicrotask(() => statusItemsStore.start());
