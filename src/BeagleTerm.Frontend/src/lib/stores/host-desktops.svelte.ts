/**
 * The desktops that other hosts' daemons own, as seen from this window.
 *
 * A desktop belongs to the daemon it runs on (this computer's, a WSL distro's, an SSH host's);
 * this window attaches to one, it does not copy it. So this store keeps no desktops of its own: it
 * remembers the LAST LISTING of each host and whether the host could be asked. A host that could
 * not be asked keeps its previous listing, marked `unreachable` — its desktops are greyed out,
 * never dropped, because "could not ask" is not "has none".
 */

import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import { desktopStore } from './desktop.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { notificationStore } from './notifications.svelte';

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
  host: string;
  status: HostStatus;
  desktops: HostDesktop[];
  attaching: string | null;
}

interface ListedPayload {
  host?: string | null;
  status: HostStatus;
  desktops?: any[];
}

/**
 * Hosts this window is connected to: one per DAEMON. Two session managers can name the same host
 * with different URI spellings (`workspace://u@h` and `workspace://u@h:2232`); the connection key
 * the backend reports is what says they are one daemon, so it decides, and the first URI (sorted)
 * stands for it.
 */
export function connectedHostUris(
  managers: Iterable<{ connectionKind?: string; connectionUri?: string | null; connectionKey?: string; state?: string }>
): string[] {
  const byDaemon = new Map<string, string>();
  for (const sm of managers) {
    if (!sm.connectionKind || sm.connectionKind === 'local' || !sm.connectionUri || sm.state !== 'connected') continue;
    const key = sm.connectionKey ?? sm.connectionUri;
    const known = byDaemon.get(key);
    if (known === undefined || sm.connectionUri < known) byDaemon.set(key, sm.connectionUri);
  }
  return [...byDaemon.values()].sort();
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

function createHostDesktopsStore() {
  let listings = $state<Record<string, HostListing>>({});

  function patch(host: string, change: Partial<HostListing>) {
    const prev = listings[host] ?? { host, status: 'loading' as HostStatus, desktops: [], attaching: null };
    listings = { ...listings, [host]: { ...prev, ...change } };
    flushSync();
  }

  // One listing per host at a time: a slow host must not collect a queue of identical questions.
  const inFlight = new Map<string, Promise<void>>();

  function refresh(host: string): Promise<void> {
    const running = inFlight.get(host);
    if (running) return running;
    const p = doRefresh(host).finally(() => inFlight.delete(host));
    inFlight.set(host, p);
    return p;
  }

  async function doRefresh(host: string): Promise<void> {
    if (!listings[host]) patch(host, {});
    const outcome = await tryRequest<ListedPayload>('desktop:list', { host }, {
      resultTypes: ['desktop:listed'],
      errorTypes: ['desktop:list:error']
    });
    if (!outcome.ok) {
      // The backend could not even answer: same as an unreachable host. Keep what was listed.
      patch(host, { status: 'unreachable' });
      return;
    }
    const { status, desktops } = outcome.value;
    if (status !== 'ok') {
      patch(host, { status });
      return;
    }
    patch(host, { status: 'ok', desktops: (desktops ?? []).map(toHostDesktop) });
  }

  /** Lists every host this window is connected to; hosts it is no longer connected to are dropped from view. */
  async function refreshConnected(): Promise<void> {
    const hosts = connectedHostUris(sessionManagerStore.sessionManagers.values());
    const next: Record<string, HostListing> = {};
    for (const h of hosts) if (listings[h]) next[h] = listings[h];
    listings = next;
    flushSync();
    await Promise.all(hosts.map((h) => refresh(h)));
  }

  /**
   * Opens a host's desktop as a tab here. A detached one is reattached first (the daemon marks it
   * a tab again); one that is already attached elsewhere is simply opened — two windows on one
   * daemon is the normal case, and live sessions follow the ordinary takeover rules.
   */
  async function attach(host: string, id: string): Promise<boolean> {
    const entry = listings[host]?.desktops.find((d) => d.id === id);
    if (!entry || listings[host]?.attaching) return false;
    patch(host, { attaching: id });
    try {
      let records: unknown[] = [entry.record];
      if (entry.detachedAt) {
        const outcome = await tryRequest<{ desktops?: unknown[] }>('desktop:reattach', { id }, {
          resultTypes: ['desktop:reattached'],
          errorTypes: ['desktop:reattach:error']
        });
        if (!outcome.ok) {
          notificationStore.showToast('Could not attach desktop', `${entry.name}: ${outcome.error.message}`, 'error');
          return false;
        }
        records = outcome.value.desktops ?? [];
      }
      desktopStore.attachOwnedDesktop(id, records);
      return true;
    } finally {
      patch(host, { attaching: null });
      void refresh(host);
    }
  }

  /** Makes a new desktop on `host` and opens it here. */
  function createOn(host: string, name?: string): string {
    const id = desktopStore.createDesktop(name, host);
    // The daemon learns of it asynchronously; list again once the create has had time to land.
    setTimeout(() => void refresh(host), 500);
    return id;
  }

  return {
    get listings() {
      return listings;
    },
    refresh,
    refreshConnected,
    attach,
    createOn,
    reset() {
      listings = {};
      inFlight.clear();
    }
  };
}

export const hostDesktopsStore = createHostDesktopsStore();
