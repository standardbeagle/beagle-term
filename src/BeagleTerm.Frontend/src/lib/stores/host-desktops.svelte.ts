/**
 * The desktops that other hosts' daemons own, as seen from this window.
 *
 * A desktop belongs to the daemon it runs on (this computer's, a WSL distro's, an SSH host's);
 * this window attaches to one, it does not copy it. So this store keeps no desktops of its own: it
 * remembers the LAST LISTING of each host and whether the host could be asked. A host that could
 * not be asked keeps its previous listing, marked `unreachable` — its desktops are greyed out,
 * never dropped, because "could not ask" is not "has none".
 *
 * Listings are keyed by the CONNECTION KEY the backend reports (spec v11 §4.2), not by URI: two
 * URIs can name one daemon, and the rail's host rows, notes and popover all speak in keys. The
 * URI a listing was asked by is kept beside it, because `desktop:list` and a new desktop take one.
 *
 * A host that leaves `connected` keeps its last good listing, marked `stale` with the time it was
 * taken (`asOf`): "On prod-db · last seen 14:02", nothing attachable, Reconnect offered (§4.2). It
 * used to be pruned the moment the host dropped, so a disconnect hid the very desktops a reconnect
 * would bring back. A host never listed successfully has nothing worth keeping and is dropped.
 */

import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import { desktopStore } from './desktop.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { connectionStore } from './connection.svelte';
import { pinnedHosts, type KnownConnection } from './pinned-hosts.svelte';
import { connectionKeyFromUri, managerConnectionKey } from '$lib/utils/connection';
import { parseSshKey } from '$lib/utils/host-name';

export type HostStatus = 'loading' | 'ok' | 'unreachable' | 'unsupported';

export interface HostDesktop {
  id: string;
  name: string;
  detachedAt?: string | null;
  processCount: number;
  /** The record as the backend sent it; handed to the renderer unchanged on attach. */
  record: unknown;
}

export interface HostListing {
  /** The connection key: what the listing is keyed by. */
  key: string;
  /** The URI the host is asked by. */
  uri: string;
  /** The backend's label for the host, when a session manager has reported one. */
  label: string | null;
  status: HostStatus;
  desktops: HostDesktop[];
  attaching: string | null;
  /** The last attach that failed, and why (§4.4: the row says so and offers Try again). */
  attachError: { id: string; message: string } | null;
  /** The host is no longer connected; `desktops` is the last listing it gave. */
  stale: boolean;
  /** When `desktops` was last listed successfully (epoch ms); null before the first. */
  asOf: number | null;
}

/** A host this window is connected to, as a listing names it. */
export interface ConnectedHost {
  key: string;
  uri: string;
  label: string | null;
}

interface ListedPayload {
  host?: string | null;
  status: HostStatus;
  desktops?: any[];
}

type ManagerLike = {
  connectionKind?: string;
  connectionUri?: string | null;
  connectionKey?: string;
  hostLabel?: string;
  state?: string;
};

/**
 * Hosts this window is connected to: one per DAEMON. Two session managers can name the same host
 * with different URI spellings (`workspace://u@h` and `workspace://u@h:2232`); the connection key
 * the backend reports is what says they are one daemon, so it decides, and the first URI (sorted)
 * stands for it. Sorted by key.
 *
 * `hostState` is the host's own connection state, by key, when known. It outranks the managers: a
 * manager adopted from `sm:active-list` is not always told when its host drops, so it can still
 * read `connected` on a host that is down. A host it called connected was listed, and the backend
 * answers `desktop:list` by connecting the host: a Disconnect was undone 27ms later, because the
 * disconnected manager's URI left the set and the adopted one's took its place.
 */
export function connectedHosts(
  managers: Iterable<ManagerLike>,
  hostState?: (key: string) => string | undefined
): ConnectedHost[] {
  const byDaemon = new Map<string, ConnectedHost>();
  for (const sm of managers) {
    if (!sm.connectionKind || sm.connectionKind === 'local' || !sm.connectionUri || sm.state !== 'connected') continue;
    const key = managerConnectionKey(sm) ?? sm.connectionUri;
    const state = hostState?.(key);
    if (state !== undefined && state !== 'connected') continue;
    const known = byDaemon.get(key);
    if (known === undefined || sm.connectionUri < known.uri) {
      byDaemon.set(key, { key, uri: sm.connectionUri, label: sm.hostLabel ?? known?.label ?? null });
    } else if (!known.label && sm.hostLabel) {
      known.label = sm.hostLabel;
    }
  }
  return [...byDaemon.values()].sort((a, b) => a.key.localeCompare(b.key));
}

/** The URIs of `connectedHosts`, sorted. */
export function connectedHostUris(managers: Iterable<ManagerLike>): string[] {
  return connectedHosts(managers).map((h) => h.uri).sort();
}

/** "last seen 14:02": when a stale listing was taken, on the 24-hour clock (§4.2). */
export function lastSeenText(asOf: number): string {
  const d = new Date(asOf);
  return `last seen ${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`;
}

export function toHostDesktop(record: any): HostDesktop {
  return {
    id: String(record.id),
    name: String(record.name ?? record.id),
    detachedAt: record.detachedAt ?? null,
    processCount: Array.isArray(record.processes) ? record.processes.length : 0,
    record
  };
}

/**
 * The hosts this window is connected to now, by its managers AND by each host's own state — plus a
 * pinned host (configured to always show) whose connection is up with no session manager on it yet:
 * Connect lists one without opening anything, and its listing must not go stale for want of a tab.
 */
function liveHosts(): ConnectedHost[] {
  const hosts = connectedHosts(
    sessionManagerStore.sessionManagers.values(),
    (key) => connectionStore.getConnectionState(key)?.state
  );
  const have = new Set(hosts.map((h) => h.key));
  for (const p of pinnedHosts.list()) {
    if (have.has(p.key) || connectionStore.getConnectionState(p.key)?.state !== 'connected') continue;
    hosts.push({ key: p.key, uri: p.uri, label: p.label });
  }
  return hosts.sort((a, b) => a.key.localeCompare(b.key));
}

/**
 * Every SSH host this window has a connection to or has had one, by the key it is reported under: what a
 * configured host is compared with to tell that it is already here (pinned-hosts). Managers too, since one
 * adopted after a reload can be connected with no state reported for its key yet.
 */
export function knownConnections(
  managers: Iterable<ManagerLike>,
  states: Iterable<readonly [string, { state: string }]>
): KnownConnection[] {
  const managed = [...managers];
  const out = new Map<string, KnownConnection>();
  const reported = new Map(states);
  for (const [key, s] of reported) {
    if (parseSshKey(key)) out.set(key, { key, uri: `workspace://${key}`, connected: s.state === 'connected' });
  }
  const up = new Set(connectedHosts(managed, (k) => reported.get(k)?.state).map((h) => h.key));
  for (const sm of managed) {
    const key = managerConnectionKey(sm);
    if (!key || !parseSshKey(key) || !sm.connectionUri) continue;
    out.set(key, { key, uri: sm.connectionUri, connected: up.has(key) });
  }
  return [...out.values()].sort((a, b) => a.key.localeCompare(b.key));
}

pinnedHosts.connections(() => knownConnections(sessionManagerStore.sessionManagers.values(), connectionStore.connectionStates));

function createHostDesktopsStore() {
  let listings = $state<Record<string, HostListing>>({});

  function patch(key: string, change: Partial<HostListing>) {
    const prev: HostListing = listings[key] ?? {
      key, uri: change.uri ?? key, label: null, status: 'loading', desktops: [], attaching: null, attachError: null,
      stale: false, asOf: null
    };
    listings = { ...listings, [key]: { ...prev, ...change } };
    flushSync();
  }

  // One listing per host at a time: a slow host must not collect a queue of identical questions.
  const inFlight = new Map<string, Promise<void>>();

  /** Lists one host. `host` names it when it has no listing yet; else the listing's own URI is used. */
  function refresh(key: string, host?: ConnectedHost | { uri: string; label?: string | null }): Promise<void> {
    const running = inFlight.get(key);
    if (running) return running;
    const p = doRefresh(key, host).finally(() => inFlight.delete(key));
    inFlight.set(key, p);
    return p;
  }

  async function doRefresh(key: string, host?: { uri: string; label?: string | null }): Promise<void> {
    const known = listings[key];
    const uri = host?.uri ?? known?.uri;
    if (!uri) return;
    const label = host?.label ?? known?.label ?? null;
    if (!known || known.uri !== uri || known.label !== label || known.stale) patch(key, { uri, label, stale: false });
    const outcome = await tryRequest<ListedPayload>('desktop:list', { host: uri }, {
      resultTypes: ['desktop:listed'],
      errorTypes: ['desktop:list:error']
    });
    if (!outcome.ok) {
      // The backend could not even answer: same as an unreachable host. Keep what was listed.
      patch(key, { status: 'unreachable' });
      return;
    }
    const { status, desktops } = outcome.value;
    if (status !== 'ok') {
      patch(key, { status });
      return;
    }
    patch(key, { status: 'ok', desktops: (desktops ?? []).map(toHostDesktop), asOf: now() });
  }

  let now = () => Date.now();

  /**
   * Lists every host this window is connected to. A host it is no longer connected to keeps its
   * last good listing as `stale`; one that never gave a good listing is dropped.
   */
  async function refreshConnected(): Promise<void> {
    const hosts = liveHosts();
    const connected = new Set(hosts.map((h) => h.key));
    const next: Record<string, HostListing> = {};
    for (const [key, l] of Object.entries(listings)) {
      if (connected.has(key)) next[key] = l;
      else if (l.asOf !== null) next[key] = l.stale ? l : { ...l, stale: true, attaching: null };
    }
    listings = next;
    flushSync();
    await Promise.all(hosts.map((h) => refresh(h.key, h)));
  }

  /**
   * Opens a host's desktop as a tab here. A detached one is reattached first (the daemon marks it
   * a tab again); one that is already attached elsewhere is simply opened — two windows on one
   * daemon is the normal case, and live sessions follow the ordinary takeover rules.
   */
  async function attach(key: string, id: string): Promise<boolean> {
    const entry = listings[key]?.desktops.find((d) => d.id === id);
    if (!entry || listings[key]?.attaching || listings[key]?.stale) return false;
    patch(key, { attaching: id, attachError: null });
    let failure: string | null = null;
    try {
      let records: unknown[] = [entry.record];
      if (entry.detachedAt) {
        const outcome = await tryRequest<{ desktops?: unknown[] }>('desktop:reattach', { id }, {
          resultTypes: ['desktop:reattached'],
          errorTypes: ['desktop:reattach:error']
        });
        if (!outcome.ok) {
          // The row stays and says why (§4.4, as Reattach failed); its button becomes Try again.
          failure = outcome.error.message || 'the host did not answer';
          return false;
        }
        records = outcome.value.desktops ?? [];
      }
      desktopStore.attachOwnedDesktop(id, records);
      return true;
    } finally {
      patch(key, { attaching: null, attachError: failure ? { id, message: failure } : null });
      void refresh(key);
    }
  }

  /** Makes a new desktop on the host at `uri` and opens it here. */
  function createOn(uri: string, name?: string): string {
    const id = desktopStore.createDesktop(name, uri);
    // The daemon learns of it asynchronously; list again once the create has had time to land.
    const listing = Object.values(listings).find((l) => l.uri === uri);
    const key = listing?.key ?? connectionKeyFromUri(uri);
    if (key) setTimeout(() => void refresh(key, { uri, label: listing?.label ?? null }), 500);
    return id;
  }

  return {
    get listings() {
      return listings;
    },
    listingFor(key: string): HostListing | undefined {
      return listings[key];
    },
    refresh,
    refreshConnected,
    liveHosts,
    attach,
    createOn,
    reset() {
      listings = {};
      inFlight.clear();
    },
    /** Test seam: the clock `asOf` is read from. */
    setClock(fn: () => number) {
      now = fn;
    }
  };
}

export const hostDesktopsStore = createHostDesktopsStore();
