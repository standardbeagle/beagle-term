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
 *
 * Between listings a listing follows its daemon: every `desktop:changed` is applied to it (`applyChange`,
 * from desktop-sync), and this window's own shutdown, close and rename at once (`desktop-edits`). It used
 * to be re-read only when the set of connected hosts changed, so a desktop that had been shut down stayed
 * on the rail, and one click on it looked like it had come back.
 */

import { flushSync } from 'svelte';
import { dayTime } from '$lib/utils/formats.svelte';
import { userOpened } from './user-open';
import { ownEditId } from './layout-commands';
import { tryRequest } from './rpc';
import { desktopStore } from './desktop.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { connectionStore } from './connection.svelte';
import { pinnedHosts, type KnownConnection } from './pinned-hosts.svelte';
import { desktopIsBack, isGone, onDesktopEdit } from './desktop-edits';
import { connectionKeyFromUri, learnedConnectionKey, managerConnectionKey } from '$lib/utils/connection';
import { parseSshKey } from '$lib/utils/host-name';

export type HostStatus = 'loading' | 'ok' | 'unreachable' | 'unsupported';

export interface HostDesktop {
  id: string;
  name: string;
  detachedAt?: string | null;
  processCount: number;
  /** Nothing recorded on it would be ended or lost by shutting it down. */
  empty: boolean;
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

/** "last seen 14:02", with the date on another day: when a stale listing was taken (§4.2). */
export function lastSeenText(asOf: number, now = Date.now()): string {
  return `last seen ${dayTime(asOf, now)}`;
}

/** What a `desktop:changed` says that a listing can use. */
export interface ListingChange {
  host?: string | null;
  op?: string;
  desktopId?: string;
  desktops?: { id: string; name?: string; detachedAt?: string | null; processes?: unknown[] }[];
  removed?: string[];
}

/** Attachment kinds that are work, or the user's unsaved text. The rest are views of something else. */
const HELD_ATTACHMENTS = new Set(['pty', 'acp', 'claude', 'editor']);

function holdsNothing(record: any): boolean {
  const processes: any[] = Array.isArray(record.processes) ? record.processes : [];
  const attachments: any[] = Array.isArray(record.attachments) ? record.attachments : [];
  return processes.every((p) => p?.type === 'browser' || p?.type === 'viewer' || p?.type === 'panel' || p?.state === 'exited')
    && !attachments.some((a) => HELD_ATTACHMENTS.has(a?.kind));
}

function records(record: any, daemonProcessId: string): boolean {
  return (Array.isArray(record?.processes) && record.processes.some((p: any) => p?.daemonProcessId === daemonProcessId))
    || (Array.isArray(record?.attachments) && record.attachments.some((a: any) => a?.kind === 'pty' && a.id === daemonProcessId));
}

/** Writes that arrive in bursts (a create and its processes) are read back once. */
const RELIST_DELAY_MS = 300;

export function toHostDesktop(record: any): HostDesktop {
  return {
    id: String(record.id),
    name: String(record.name ?? record.id),
    detachedAt: record.detachedAt ?? null,
    processCount: Array.isArray(record.processes) ? record.processes.length : 0,
    empty: holdsNothing(record),
    record
  };
}

/** The key a listing stands under: the backend's for its URI once it has said one, else the key it was made with. */
function listingKey(key: string, uri: string | undefined): string {
  return (uri && learnedConnectionKey(uri)) || key;
}

/**
 * The listings, one per daemon. A host is listed before it has said its connection key, under the address the
 * user typed (`u@h`); once the key is known (`u@h:2232`) that listing stands under it, joined with one made there.
 */
function byLearnedKey(made: Record<string, HostListing>): Record<string, HostListing> {
  const all = Object.values(made);
  if (all.every((l) => listingKey(l.key, l.uri) === l.key)) return made;
  const out: Record<string, HostListing> = {};
  for (const l of all) if (listingKey(l.key, l.uri) === l.key) out[l.key] = l;
  for (const l of all) {
    const key = listingKey(l.key, l.uri);
    if (key === l.key) continue;
    const there = out[key];
    out[key] = there ? joined(there, l) : { ...l, key };
  }
  return out;
}

/** Two listings of one daemon: the desktops of the later good one, and what is under way on either. */
function joined(there: HostListing, l: HostListing): HostListing {
  const latest = (l.asOf ?? -1) > (there.asOf ?? -1) ? l : there;
  return {
    ...there,
    label: there.label ?? l.label,
    status: latest.status,
    desktops: latest.desktops,
    asOf: latest.asOf,
    stale: there.stale && l.stale,
    attaching: there.attaching ?? l.attaching,
    attachError: there.attachError ?? l.attachError
  };
}

/**
 * The hosts this window is connected to now, by its managers AND by each host's own state — plus a
 * pinned host (configured to always show) whose connection is up with no session manager on it yet:
 * Connect lists one without opening anything, and its listing must not go stale for want of a tab. The same for a
 * listed host whose connection is up.
 */
function liveHostsWith(listed: Iterable<HostListing>): ConnectedHost[] {
  const hosts = connectedHosts(
    sessionManagerStore.sessionManagers.values(),
    (key) => connectionStore.getConnectionState(key)?.state
  );
  const have = new Set(hosts.map((h) => h.key));
  for (const p of pinnedHosts.list()) {
    if (have.has(p.key) || connectionStore.getConnectionState(p.key)?.state !== 'connected') continue;
    hosts.push({ key: p.key, uri: p.uri, label: p.label });
    have.add(p.key);
  }
  // Reconnected with no tab on it: its listing is current, not "last seen".
  for (const l of listed) {
    if (have.has(l.key) || l.stale || connectionStore.getConnectionState(l.key)?.state !== 'connected') continue;
    hosts.push({ key: l.key, uri: l.uri, label: l.label });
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
  let made = $state<Record<string, HostListing>>({});
  // Read through the learned keys, so no moment shows a host under both.
  const listings = $derived(byLearnedKey(made));
  const liveHosts = () => liveHostsWith(Object.values(listings));

  function patch(key: string, change: Partial<HostListing>) {
    const prev: HostListing = listings[key] ?? {
      key, uri: change.uri ?? key, label: null, status: 'loading', desktops: [], attaching: null, attachError: null,
      stale: false, asOf: null
    };
    made = { ...listings, [key]: { ...prev, ...change } };
    flushSync();
  }

  // One listing per host at a time: a slow host must not collect a queue of identical questions. A question the window
  // asked of a connection that has ended since is no longer in here (`refreshConnected`): its answer is not used, and the
  // host is asked again when it is back (model `host-back-is-listed`).
  const inFlight = new Map<string, Promise<void>>();
  /** The ones the user asked (Connect) that have not brought the host up yet: its being down does not end those. */
  const askedByUser = new Set<Promise<void>>();

  /**
   * Lists one host. `host` names it when it has no listing yet; else the listing's own URI is used. `byUser`: the rail's
   * Connect, which a listing already under way (the window's own, refused by a disconnected host) must not stand in for.
   */
  function refresh(key: string, host?: ConnectedHost | { uri: string; label?: string | null }, byUser = false): Promise<void> {
    key = listingKey(key, host?.uri);
    const running = inFlight.get(key);
    if (running && !byUser) return running;
    const p: Promise<void> = doRefresh(key, host, byUser, () => inFlight.get(key) === p).finally(() => {
      askedByUser.delete(p);
      if (inFlight.get(key) === p) inFlight.delete(key);
    });
    inFlight.set(key, p);
    if (byUser) askedByUser.add(p);
    return p;
  }

  async function doRefresh(key: string, host: { uri: string; label?: string | null } | undefined, byUser: boolean, wanted: () => boolean): Promise<void> {
    const known = listings[key];
    const uri = host?.uri ?? known?.uri;
    if (!uri) return;
    const label = host?.label ?? known?.label ?? null;
    if (!known || known.uri !== uri || known.label !== label || known.stale) patch(key, { uri, label, stale: false });
    const outcome = await tryRequest<ListedPayload>('desktop:list', { host: uri, ...(byUser ? userOpened() : {}) }, {
      resultTypes: ['desktop:listed'],
      errorTypes: ['desktop:list:error']
    });
    if (!wanted()) return;
    // The host may have said its key while it was asked.
    key = listingKey(key, uri);
    // The backend could not even answer: same as an unreachable host. Keep what was listed.
    const status = outcome.ok ? outcome.value.status : 'unreachable';
    if (!outcome.ok || status !== 'ok') {
      // A host dropped from the rail meanwhile is not put back by a refusal.
      if (listings[key]) patch(key, { status });
      return;
    }
    patch(key, {
      uri, label, stale: false, status, asOf: now(),
      desktops: (outcome.value.desktops ?? []).map(toHostDesktop).filter((d) => !isGone(d.id))
    });
  }

  let now = () => Date.now();

  /** Rewrites the desktops of every listing `change` alters. */
  function edit(change: (d: HostDesktop) => HostDesktop | null): void {
    let touched = false;
    const next: Record<string, HostListing> = {};
    for (const [key, l] of Object.entries(listings)) {
      const desktops = l.desktops.map(change).filter((d): d is HostDesktop => d !== null);
      const same = desktops.length === l.desktops.length && desktops.every((d, i) => d === l.desktops[i]);
      next[key] = same ? l : { ...l, desktops };
      touched ||= !same;
    }
    if (!touched) return;
    made = next;
    flushSync();
  }

  onDesktopEdit((e) => edit((d) => {
    if (d.id !== e.id) return d;
    if (e.kind === 'gone') return null;
    const change = e.kind === 'renamed' ? { name: e.name } : { detachedAt: e.at };
    return { ...d, ...change, record: { ...(d.record as object), ...change } };
  }));

  const relists = new Map<string, ReturnType<typeof setTimeout>>();

  /** Reads one host again shortly, unless it has gone down: asking a host that is down connects it. */
  function relistSoon(key: string): void {
    if (relists.has(key)) return;
    relists.set(key, setTimeout(async () => {
      relists.delete(key);
      // A listing already under way was asked before this change.
      await inFlight.get(key);
      const host = liveHosts().find((h) => h.key === key);
      if (host) void refresh(key, host);
    }, RELIST_DELAY_MS));
  }

  /**
   * One announced write on a host. What its rows say is applied as it is; a change whose rows are not
   * enough (a desktop not listed yet, or attachments, which rows never carry) has the host read again.
   */
  function applyChange(c: ListingChange): void {
    for (const id of c.removed ?? []) edit((d) => (d.id === id ? null : d));
    if (c.op === 'create' && c.desktopId) desktopIsBack(c.desktopId);
    if (!c.host) return;
    const listing = Object.values(listings).find((l) => l.uri === c.host) ?? listings[connectionKeyFromUri(c.host) ?? ''];
    if (!listing || listing.stale) return;

    const open = new Set(desktopStore.desktops.map((d) => d.id));
    const rows = new Map((c.desktops ?? []).filter((r) => !isGone(r.id)).map((r) => [r.id, r]));
    edit((d) => {
      const row = rows.get(d.id);
      if (!row) return d;
      // Open here: the tab shows it, and closing it brings a whole row. Not redrawn for every cwd change.
      if (open.has(d.id) && !row.detachedAt && !d.detachedAt && d.name === row.name) return d;
      const attachments = (d.record as { attachments?: unknown }).attachments;
      return toHostDesktop({ ...(d.record as object), ...row, detachedAt: row.detachedAt ?? null, attachments });
    });

    const listed = new Set(listing.desktops.map((d) => d.id));
    const attachment = c.op === 'recordAttachment' || c.op === 'forgetAttachment';
    const about = [...rows.keys(), ...(c.desktopId ? [c.desktopId] : [])];
    if ([...rows.keys()].some((id) => !listed.has(id)) || (attachment && about.some((id) => !open.has(id)))) relistSoon(listing.key);
  }

  /**
   * Lists every host this window is connected to. A host it is no longer connected to keeps its
   * last good listing as `stale`; one that never gave a good listing is dropped.
   */
  async function refreshConnected(): Promise<void> {
    const hosts = liveHosts();
    const connected = new Set(hosts.map((h) => h.key));
    // Every question that is out, also one whose listing left the rail while the user's Connect was on its way.
    for (const [key, asked] of [...inFlight]) {
      // It is up: from here on the user's question belongs to this connection, as any other does.
      if (connected.has(key)) askedByUser.delete(asked);
      else if (!askedByUser.has(asked)) inFlight.delete(key);
    }
    const next: Record<string, HostListing> = {};
    for (const [key, l] of Object.entries(listings)) {
      if (connected.has(key)) next[key] = l;
      else if (l.asOf !== null) next[key] = l.stale ? l : { ...l, stale: true, attaching: null };
    }
    made = next;
    flushSync();
    await Promise.all(hosts.map((h) => refresh(h.key, h)));
  }

  /**
   * Opens a host's desktop as a tab here. A detached one is reattached first (the daemon marks it
   * a tab again); one that is already attached elsewhere is simply opened — two windows on one
   * daemon is the normal case, and live sessions follow the ordinary takeover rules.
   */
  async function attach(key: string, id: string): Promise<boolean> {
    const listing = listings[key];
    const entry = listing?.desktops.find((d) => d.id === id);
    if (!entry || listing.attaching || listing.stale) return false;
    patch(key, { attaching: id, attachError: null });
    let failure: string | null = null;
    try {
      let records: unknown[] = [entry.record];
      if (entry.detachedAt) {
        const outcome = await tryRequest<{ desktops?: unknown[] }>('desktop:reattach', { id, ...userOpened(), originRequestId: ownEditId() }, {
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
      // The host may have said its key meanwhile.
      key = listingKey(key, listing.uri);
      patch(key, { attaching: null, attachError: failure ? { id, message: failure } : null });
      // The host may have gone while it was reattached: its listing then stays the last one it gave, and it is not asked.
      if (!listings[key]?.stale) void refresh(key);
    }
  }

  /** Makes a new desktop on the host at `uri` and opens it here. */
  function createOn(uri: string, name?: string): string {
    const id = desktopStore.createDesktop(name, uri, { byUser: true });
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
    /** The host a desktop was listed on; undefined for this computer's own. */
    ownerOf(id: string): HostListing | undefined {
      return Object.values(listings).find((l) => l.desktops.some((d) => d.id === id));
    },
    /** The desktop a terminal is recorded on that is no tab here and can be opened: a tile of it, or a block's terminal. */
    notOpenWith(daemonProcessId: string): { key: string; id: string; name: string } | undefined {
      const open = new Set(desktopStore.desktops.map((d) => d.id));
      for (const l of Object.values(listings)) {
        if (l.stale) continue;
        const d = l.desktops.find((x) => !open.has(x.id) && records(x.record, daemonProcessId));
        if (d) return { key: l.key, id: d.id, name: d.name };
      }
      return undefined;
    },
    refresh,
    refreshConnected,
    applyChange,
    /** The host's announcements skipped one, or it restarted: what it lists has to be read again. */
    relistHost(host: string | null): void {
      const l = host ? Object.values(listings).find((x) => x.uri === host) ?? listings[connectionKeyFromUri(host) ?? ''] : undefined;
      if (l) relistSoon(l.key);
    },
    liveHosts,
    attach,
    createOn,
    reset() {
      made = {};
      inFlight.clear();
      askedByUser.clear();
      for (const t of relists.values()) clearTimeout(t);
      relists.clear();
    },
    /** Test seam: the clock `asOf` is read from. */
    setClock(fn: () => number) {
      now = fn;
    }
  };
}

export const hostDesktopsStore = createHostDesktopsStore();
