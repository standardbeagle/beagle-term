import { flushSync } from 'svelte';
import { hostIdentity } from '$lib/stores/host-identity.svelte';
import { LOCAL_HOST, isRemoteRoute, THIS_COMPUTER, type InboxHost, type RowHost } from './inbox-model';

interface HostRecord {
  key: string;
  label: string | null;
}

/** A remote host as `hosts:list` / `hosts:changed` describe it (W3-contract.md §3.3). */
export interface RemoteHost {
  /** The route id requests about it name as `sessionManagerId` (`host:<connection key>`). */
  sessionManagerId: string;
  connectionKey: string;
  hostLabel: string | null;
  computerName: string | null;
  state: 'connecting' | 'online' | 'offline';
  why: string | null;
  /** With `needs-setup`: what the host lacks and the command that fixes it, composed by the web host. */
  setup?: string | null;
}

/** What the phone says about a host it cannot show, by the web host's word for why. */
const OFFLINE_WORDS: Record<string, string> = {
  'not-running': 'is not running BeagleTerm right now. Open BeagleTerm on your computer to connect.',
  'sign-in': 'needs you to sign in. Open BeagleTerm on your computer to connect.',
  'too-old': 'runs an older BeagleTerm. Open BeagleTerm on your computer to update it.',
  'needs-setup': 'needs setup before BeagleTerm can run there.',
  unreachable: 'cannot be reached right now. Open BeagleTerm on your computer to connect.'
};

function parseRemoteHosts(raw: unknown): RemoteHost[] {
  const list = raw && typeof raw === 'object' ? (raw as { hosts?: unknown }).hosts : undefined;
  if (!Array.isArray(list)) return [];
  const str = (v: unknown) => (typeof v === 'string' && v ? v : null);
  const out: RemoteHost[] = [];
  for (const h of list) {
    if (!h || typeof h !== 'object') continue;
    const r = h as Record<string, unknown>;
    const id = str(r.sessionManagerId);
    const key = str(r.connectionKey);
    if (!id || !key || key === LOCAL_HOST) continue;
    const state = r.state === 'online' || r.state === 'offline' ? r.state : 'connecting';
    out.push({ sessionManagerId: id, connectionKey: key, hostLabel: str(r.hostLabel), computerName: str(r.computerName), state, why: str(r.why), ...(str(r.setup) ? { setup: str(r.setup) } : {}) });
  }
  return out;
}

export interface Stamped {
  sessionId?: string;
  sessionManagerId?: string;
}

export type InboxHosts = ReturnType<typeof createInboxHosts>;

/** The hosts the phone reads, this computer among them, and which one a frame came from or a request goes to. */
export function createInboxHosts(changes: {
  /** Nothing of it is current any more; `away`: it may come back (it is still watched). */
  gone(hostKey: string, away?: boolean): void;
  /** It came online: to be listed through its route id. */
  online(routing: string): void;
}) {
  /** Route id → the remote host it reaches, from `hosts:list` / `hosts:changed` (absent: this computer). */
  const hosts = new Map<string, HostRecord>();
  /** One routing id per host to list through; `null` is this computer. A remote host is here while it is online. */
  const listVia = new Map<string, string | null>([[LOCAL_HOST, null]]);
  /** Every remote host the web host watches, as it last said. */
  let remote = $state<RemoteHost[]>([]);

  const hostKeyOf = (sessionManagerId: string | null | undefined): string =>
    (sessionManagerId && hosts.get(sessionManagerId)?.key) || LOCAL_HOST;
  /** The id a frame is attributed by: a known remote host's route id first, else what it names. */
  const stampOf = (p: Stamped): string | null => rowHostOf(p).via ?? p.sessionManagerId ?? p.sessionId ?? null;
  /** A frame naming a remote route this page does not show (offline, forgotten, raced its drop): not a row. */
  const fromHiddenHost = (p: Stamped): boolean =>
    [p.sessionId, p.sessionManagerId].some((id) => isRemoteRoute(id) && !isListed(id));
  const isListed = (routeId: string): boolean => {
    const known = hosts.get(routeId);
    return !!known && listVia.get(known.key) === routeId;
  };
  /**
   * The host a frame came from. A remote host's pushes carry its route id as `sessionId` (and a daemon's own
   * `sessionManagerId` beside it, which this page does not route by), so the route id is looked for in both.
   */
  function rowHostOf(p: Stamped): RowHost {
    for (const id of [p.sessionId, p.sessionManagerId]) {
      const known = id ? hosts.get(id) : undefined;
      if (id && known) return { key: known.key, via: id };
    }
    return THIS_COMPUTER;
  }
  const rowHostVia = (routing: string | null): RowHost =>
    routing && hosts.has(routing) ? { key: hosts.get(routing)!.key, via: routing } : THIS_COMPUTER;

  const isOffline = (hostKey: string): boolean => remote.some((h) => h.connectionKey === hostKey && h.state !== 'online');

  /**
   * The web host's whole list, as `hosts:list` answers and `hosts:changed` pushes it. A host that came online is
   * listed through its route id; one that went offline is dropped and shown as a banner; one no longer watched
   * is forgotten.
   */
  function apply(raw: unknown): void {
    const next = parseRemoteHosts(raw);
    const was = new Map(remote.map((h) => [h.sessionManagerId, h] as const));
    const now = new Set(next.map((h) => h.sessionManagerId));
    for (const [id, h] of was) {
      if (now.has(id)) continue;
      hosts.delete(id);
      listVia.delete(h.connectionKey);
      changes.gone(h.connectionKey);
    }
    const toList: string[] = [];
    for (const h of next) {
      hosts.set(h.sessionManagerId, { key: h.connectionKey, label: h.hostLabel });
      if (h.computerName) hostIdentity.learn(h.connectionKey, h.computerName);
      const online = h.state === 'online';
      const listedNow = listVia.get(h.connectionKey) === h.sessionManagerId;
      if (online && !listedNow) {
        listVia.set(h.connectionKey, h.sessionManagerId);
        toList.push(h.sessionManagerId);
      } else if (!online && listedNow) {
        listVia.delete(h.connectionKey);
        changes.gone(h.connectionKey, true);
      }
    }
    remote = next;
    flushSync();
    for (const id of toList) changes.online(id);
  }

  /** The remote hosts that are offline, as the inbox shows them. */
  function offline(): InboxHost[] {
    const out: InboxHost[] = [];
    for (const h of remote) {
      if (h.state !== 'offline') continue;
      out.push({
        sessionManagerId: h.sessionManagerId,
        hostKey: h.connectionKey,
        label: h.hostLabel,
        reachable: false,
        reason: h.why === 'needs-setup' && h.setup ? `needs setup: ${h.setup}` : OFFLINE_WORDS[h.why ?? 'unreachable'] ?? OFFLINE_WORDS.unreachable
      });
    }
    return out;
  }

  return {
    /** The remote hosts the web host watches, and whether each is online. */
    get remote(): readonly RemoteHost[] { return remote; },
    hosts: hosts as ReadonlyMap<string, HostRecord>,
    listVia: listVia as ReadonlyMap<string, string | null>,
    hostKeyOf, stampOf, fromHiddenHost, rowHostOf, rowHostVia, isOffline, apply, offline
  };
}
