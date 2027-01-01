/**
 * The hosts this window is connected to, and the one way to hear and ask what is a HOST's and no terminal's: posts and
 * questions, surfaces, reviews, checks, projects, the backlog, status items, a pending shutdown, the terminals' activity.
 *
 * The backend keeps a link per host for as long as it is connected to it (`HostLinks.cs`), with or without a tab there,
 * and says so with `host:linked` / `host:unlinked`. A link has an id, `host:<connection key>`, that routes a request to
 * that host like a session manager's does — over the connection that is up, never starting or connecting anything — and
 * that every host-wide frame (`post:changed`, `surface:changed`, …) is stamped with.
 *
 * The stores of those things list their host in `onLinked`, which also subscribes this window to its changes. It runs
 * again for a connection that replaces one and after this page lost its own link to the backend, so whatever changed
 * meanwhile is in the list. They used to list on `sm:connected`: a window whose tabs are all on other hosts never showed a
 * question asked on this computer.
 *
 * What needs a SESSION on the host — a viewer, a port forward, a typed line — takes `managerOn`, which may find none.
 */
import { SvelteMap } from 'svelte/reactivity';
import { hostRoutes } from './host-routes';
import { on, onConnectionChange } from './messages';
import { tryRequest } from './rpc';
import { onSessionManagerGone } from './session-manager-gone';
import { sessionManagerStore } from './session-manager.svelte';
import { hostKeyOfRouteId, hostRouteId, managerConnectionKey } from '$lib/utils/connection';

export interface HostLink {
  /** The link's route id, `host:<connection key>`. */
  sessionManagerId: string;
  connectionKey: string;
  hostLabel?: string | null;
  connectionKind?: string | null;
  /** How a tab on the host names it. */
  uri?: string | null;
  /** Which of the backend's connections this is. */
  epoch?: number;
}

/** The host an id is on: a link's own, or the session manager's. Undefined for one this page does not know. */
export function hostKeyOfRoute(id: string | null | undefined): string | undefined {
  if (!id) return undefined;
  const linked = hostKeyOfRouteId(id);
  if (linked) return linked;
  const sm = sessionManagerStore.getSessionManager(id);
  return sm ? managerConnectionKey(sm) || 'local' : undefined;
}

function createHostLinks() {
  const links = new SvelteMap<string, HostLink>();
  const linkedHandlers = new Set<(link: HostLink) => void>();
  const goneHandlers = new Set<(hostKey: string, routeId: string) => void>();
  /** Hosts linked since this page last told it had lost one: what its stores may hold something of. */
  const heard = new Set<string>();
  let answered = false;
  let unsubs: Array<() => void> = [];

  function tell(link: HostLink) {
    for (const handler of [...linkedHandlers]) handler(link);
  }

  function linked(link: HostLink | null | undefined, again = false) {
    if (!link?.sessionManagerId || !link.connectionKey) return;
    const prior = links.get(link.connectionKey);
    links.set(link.connectionKey, link);
    heard.add(link.connectionKey);
    if (again || !prior || prior.epoch !== link.epoch) tell(link);
  }

  /** A host with neither a link nor a session manager is gone from this window. `closed` is a manager that just ended. */
  function forgetUnused(closed?: string) {
    for (const hostKey of [...heard]) {
      if (links.has(hostKey) || sessionManagerStore.managersOn(hostKey).some((m) => m.id !== closed)) continue;
      heard.delete(hostKey);
      for (const handler of [...goneHandlers]) handler(hostKey, hostRouteId(hostKey));
    }
  }

  function unlinked(hostKey: string | undefined) {
    if (hostKey && links.delete(hostKey)) forgetUnused();
  }

  /** What the backend is linked to now; `again` when this page may have missed frames of a link it knows. */
  async function ask(again: boolean): Promise<void> {
    const outcome = await tryRequest<{ links?: HostLink[] }>('host:links', {});
    // No answer is no link to the backend: its return asks again.
    if (!outcome.ok || !Array.isArray(outcome.value.links)) return;
    answered = true;
    const now = outcome.value.links;
    for (const key of [...links.keys()]) if (!now.some((l) => l.connectionKey === key)) unlinked(key);
    for (const link of now) linked(link, again);
  }

  return {
    /** Calls `handler` for every host linked now, and for each connection from then on. Returns its undo. */
    onLinked(handler: (link: HostLink) => void): () => void {
      linkedHandlers.add(handler);
      for (const link of links.values()) handler(link);
      return () => linkedHandlers.delete(handler);
    },
    /** Calls `handler` when the window has neither a connection nor a session left on a host. */
    onGone(handler: (hostKey: string, routeId: string) => void): () => void {
      goneHandlers.add(handler);
      return () => goneHandlers.delete(handler);
    },
    get all(): HostLink[] {
      return [...links.values()];
    },
    get(hostKey: string): HostLink | undefined {
      return links.get(hostKey);
    },
    /** Whether the window has no connection to a host now; a tab there is not needed. This computer's own daemon keeps what is given, so it is never away. */
    isAway(hostKey: string): boolean {
      return hostKey !== 'local' && !links.has(hostKey);
    },
    /** The id to ask a host's daemon through: its link, else a session manager there. Undefined when neither is here. */
    routeTo(hostKey: string): string | undefined {
      return links.get(hostKey)?.sessionManagerId ?? this.managerOn(hostKey);
    },
    /** A session manager on the host, a connected one first. */
    managerOn(hostKey: string): string | undefined {
      return this.managerIdsOn(hostKey)[0];
    },
    /** Every session manager this page knows on the host, connected ones first. One may have ended without word. */
    managerIdsOn(hostKey: string): string[] {
      const ms = sessionManagerStore.managersOn(hostKey);
      return [...ms.filter((m) => m.state === 'connected'), ...ms.filter((m) => m.state !== 'connected')].map((m) => m.id);
    },
    start() {
      if (unsubs.length) return;
      unsubs = [
        on<HostLink>('host:linked', (p) => linked(p)),
        on<{ connectionKey?: string }>('host:unlinked', (p) => unlinked(p?.connectionKey)),
        onSessionManagerGone(forgetUnused),
        onConnectionChange((c) => {
          if (c.status === 'connected' && (c.reconnected || !answered)) void ask(c.reconnected);
        })
      ];
      void ask(false);
    },
    stop() {
      for (const u of unsubs) u();
      unsubs = [];
    },
    /** Test seam. */
    reset() {
      links.clear();
      heard.clear();
      answered = false;
    }
  };
}

/** Started by the window (window-start.ts); a store may subscribe before that. */
export const hostLinks = createHostLinks();

hostRoutes.bind({
  reaches: (hostKey) => hostLinks.routeTo(hostKey) !== undefined,
  idOf: (hostKey) => hostLinks.routeTo(hostKey),
  keyOf: hostKeyOfRoute,
  onLinked: (handler) => hostLinks.onLinked(handler),
  onGone: (handler) => hostLinks.onGone(handler)
});
