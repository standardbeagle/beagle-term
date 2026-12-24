/**
 * Which hosts can be asked, and how a request or a push names one: what the backlog and the projects of every host need, in
 * the BeagleTerm window and on a phone alike. The window answers with its host links (host-links.svelte.ts), the phone with the
 * hosts its computer watches (mobile/phone-hosts.svelte.ts). A store may ask to be told before either is there.
 */
export interface LinkedHost {
  /** What a request to the host names as `sessionManagerId`; none for the computer that answers this page itself. */
  sessionManagerId?: string;
  connectionKey: string;
}

export interface HostRoutes {
  reaches(hostKey: string): boolean;
  /** As `LinkedHost.sessionManagerId`. Ask `reaches` first: undefined is also an answer. */
  idOf(hostKey: string): string | undefined;
  /** The host a push is from, by the id it is stamped with. Undefined for one this page does not know. */
  keyOf(id: string | null | undefined): string | undefined;
  /** Every host that can be asked now, and each one again whenever it is back. */
  onLinked(handler: (host: LinkedHost) => void): () => void;
  onGone(handler: (hostKey: string) => void): () => void;
}

let bound: HostRoutes | null = null;
const waiting = new Set<(routes: HostRoutes) => void>();

function subscribe(attach: (routes: HostRoutes) => () => void): () => void {
  if (bound) return attach(bound);
  let undo: (() => void) | null = null;
  const later = (routes: HostRoutes) => { undo = attach(routes); };
  waiting.add(later);
  return () => {
    waiting.delete(later);
    undo?.();
  };
}

export const hostRoutes = {
  /** By the window or by the phone, as it starts. */
  bind(routes: HostRoutes): void {
    bound = routes;
    const first = [...waiting];
    waiting.clear();
    for (const attach of first) attach(routes);
  },
  reaches: (hostKey: string): boolean => bound?.reaches(hostKey) ?? false,
  idOf: (hostKey: string): string | undefined => bound?.idOf(hostKey),
  keyOf: (id: string | null | undefined): string | undefined => bound?.keyOf(id),
  onLinked: (handler: (host: LinkedHost) => void): (() => void) => subscribe((r) => r.onLinked(handler)),
  onGone: (handler: (hostKey: string) => void): (() => void) => subscribe((r) => r.onGone(handler))
};
