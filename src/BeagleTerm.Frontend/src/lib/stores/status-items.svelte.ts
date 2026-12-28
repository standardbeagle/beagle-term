/**
 * Status-bar items (docs/features/status-items.md): every connected host's items, as its daemon holds them.
 *
 * A mirror, never an owner: each host's daemon keeps the items terminals pushed (`bctl status set`) and runs the
 * commands configured in Settings; this store holds what it said (`status:list` on connect, then `status:changed`,
 * which always carries the host's whole list) and tells each host which commands this window configured for it
 * (`status:configure`) when it connects and whenever Settings change. A host that is not connected is told nothing and
 * runs nothing.
 *
 * Keyed by daemon instance, and heard from every host this window is connected to (host-links.svelte.ts).
 */
import { flushSync } from 'svelte';
import { on } from './messages';
import { tryRequest } from './rpc';
import { hostLinks } from './host-links.svelte';
import { configureItemsFor, parseStatusItems, type HostedStatusItem, type StatusCommandSetting, type StatusItem } from '$lib/utils/status-items';

interface ListResult { sessionManagerId?: string; daemonInstanceId?: string; items?: unknown }
interface ChangedPayload { sessionManagerId?: string; sessionId?: string; daemonInstanceId?: string; items?: unknown }

interface HostEntry {
  daemonInstanceId: string;
  /** The routes this daemon was heard through; the first addresses it. */
  sessionManagerIds: string[];
  items: StatusItem[];
}

/** What the store needs from the rest of the window. Injected so the store is testable on its own. */
export interface StatusItemsDeps {
  /** The host a route is to (`local`, or its connection key) and how to name it. */
  hostOf(sessionManagerId: string): { key: string; label: string } | null;
  /** The route to each connected host. */
  connectedHosts(): string[];
  /** The commands configured in Settings; null while they are not known, and no host is told anything then. */
  configured(): readonly StatusCommandSetting[] | null;
}

function createStatusItemsStore() {
  let hosts = $state<Record<string, HostEntry>>({});
  let unsubs: Array<() => void> = [];
  let deps: StatusItemsDeps | null = null;

  function put(daemonInstanceId: string, sessionManagerId: string | undefined, raw: unknown): void {
    const ids = hosts[daemonInstanceId]?.sessionManagerIds ?? [];
    hosts = {
      ...withoutReplaced(daemonInstanceId, sessionManagerId),
      [daemonInstanceId]: {
        daemonInstanceId,
        sessionManagerIds: sessionManagerId && !ids.includes(sessionManagerId) ? [...ids, sessionManagerId] : ids,
        items: parseStatusItems(raw)
      }
    };
    flushSync();
  }

  /**
   * The hosts without the daemon that `daemonInstanceId` replaced. A host runs one daemon, so another instance heard on
   * the same host is one that has ended (an upgrade, a restart). The link stays up across a live upgrade, so nothing else
   * says it went, and its items stood frozen beside the new daemon's.
   */
  function withoutReplaced(daemonInstanceId: string, sessionManagerId: string | undefined): Record<string, HostEntry> {
    if (!sessionManagerId) return hosts;
    const key = deps?.hostOf(sessionManagerId)?.key;
    const sameHost = (id: string) => id === sessionManagerId || (key !== undefined && deps?.hostOf(id)?.key === key);
    return Object.fromEntries(
      Object.entries(hosts).filter(([k, h]) => k === daemonInstanceId || !h.sessionManagerIds.some(sameHost))
    );
  }

  function changed(p: ChangedPayload): void {
    if (!p?.daemonInstanceId) return;
    put(p.daemonInstanceId, p.sessionId ?? p.sessionManagerId, p.items);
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
    const configured = deps.configured();
    if (!configured) return;
    // An older daemon refuses (`unsupported`): it has no status items, and there is nothing to do about it.
    await tryRequest('status:configure', { sessionManagerId, items: configureItemsFor(configured, host.key) });
  }

  /** A host went: its items go. */
  function connectionState(p: { connectionKey?: string; state?: string }): void {
    if (!deps || !p.connectionKey) return;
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
    for (const sm of deps.connectedHosts()) {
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
        // A connection that replaces one included: a daemon that restarted under it forgot everything.
        hostLinks.onLinked((l) => {
          void refresh(l.sessionManagerId);
          void configure(l.sessionManagerId);
        }),
        on<{ connectionKey?: string; state?: string }>('connection:stateChanged', connectionState),
        hostLinks.onGone((_hostKey, routeId) => forget(routeId))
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
