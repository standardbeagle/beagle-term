/**
 * The phone's service worker, as plain functions (DESIGN.md "Push (W6)"): what a push shows, and where a tap goes.
 * `sw.ts` is the worker's entry and only calls `installServiceWorker(self)`; everything it does is here, so vitest
 * drives it with a fake worker scope.
 *
 * A push carries `{kind, ref, count}` and nothing from the screen (the web host decides when, from the daemon's own
 * activity states); `name` is present only for a device whose user opted in to see the terminal's name. A
 * notification is tagged by its item, so a newer one for the same terminal replaces the older, and a tap opens
 * `/m/#ref=…`, which the inbox focuses (`refFromHash`).
 *
 * This module must import nothing: it is bundled into `/m/sw.js` on its own, a classic worker script
 * (vite.config.ts fails the build if the worker chunk imports anything).
 */

export interface PushPayload {
  kind: string;
  /** The item: `term:<processId>` or `post:<postId>`; null for a test or an unaddressed catch-up. */
  ref: string | null;
  /** How many items need the user now (the app badge). */
  count: number;
  /** The terminal's name, only for a device that opted in. */
  name: string | null;
}

/** The notification's text when it names nothing (the default; DESIGN.md "Push content"). */
export const DEFAULT_TEXT = 'An agent needs you';
export const TITLE = 'BeagleTerm';
export const MOBILE_PATH = '/m/';
/** What a page hears from the worker when a notification is tapped while it is open. */
export const FOCUS_MESSAGE = 'beagle:focus-ref';

const MAX_NAME = 80;

/** A push's JSON, made safe: unknown fields dropped, a kind always present, a name bounded. */
export function parsePayload(raw: unknown): PushPayload {
  const p = raw && typeof raw === 'object' ? (raw as Record<string, unknown>) : {};
  const str = (v: unknown) => (typeof v === 'string' && v ? v : null);
  const name = str(p.name);
  return {
    kind: str(p.kind) ?? 'needs-input',
    ref: str(p.ref),
    count: typeof p.count === 'number' && Number.isFinite(p.count) && p.count >= 0 ? Math.floor(p.count) : 0,
    name: name ? name.replace(/[\u0000-\u001f\u007f]/g, '').slice(0, MAX_NAME) : null
  };
}

/** Where a tap on an item goes. */
export function urlForRef(ref: string | null): string {
  return ref ? `${MOBILE_PATH}#ref=${encodeURIComponent(ref)}` : MOBILE_PATH;
}

/** The item a `/m/#ref=…` URL names, or null. */
export function refFromHash(hash: string): string | null {
  const m = /(?:^#|&)ref=([^&]*)/.exec(hash);
  if (!m) return null;
  try {
    const ref = decodeURIComponent(m[1]);
    return /^(term|post):[^\s]{1,200}$/.test(ref) ? ref : null;
  } catch {
    return null;
  }
}

export interface NotificationSpec {
  title: string;
  options: {
    body: string;
    tag: string;
    renotify: boolean;
    icon: string;
    badge: string;
    data: { url: string; ref: string | null };
  };
}

/** The body text: content-free unless the device opted in to the name. */
export function bodyFor(p: PushPayload): string {
  switch (p.kind) {
    case 'turn-ended':
      return p.name ? `${p.name} finished` : 'An agent finished';
    case 'consent':
      return p.name ? `${p.name} needs your permission` : DEFAULT_TEXT;
    case 'catch-up':
      return p.count > 1 ? `${p.count} agents need you` : DEFAULT_TEXT;
    case 'test':
      return 'Notifications are on.';
    case CLEAR_KIND:
      return SETTLED_TEXT;
    default:
      return p.name ? `${p.name} needs you` : DEFAULT_TEXT;
  }
}

/** What `showNotification` is called with for a push. */
export function notificationFor(p: PushPayload): NotificationSpec {
  return {
    title: TITLE,
    options: {
      body: bodyFor(p),
      // One notification per item: a newer push for the same terminal replaces the older one.
      tag: p.ref ?? `beagle-${p.kind}`,
      renotify: true,
      icon: '/m/icon-192.png',
      badge: '/m/icon-192.png',
      data: { url: urlForRef(p.ref), ref: p.ref }
    }
  };
}

// ---- the worker -------------------------------------------------------------------------------------------
// Minimal shapes of the service worker API this uses (the DOM lib does not declare a worker's scope).

export interface WindowClientLike {
  url: string;
  focused?: boolean;
  focus(): Promise<unknown>;
  postMessage(message: unknown): void;
}

export interface ClientsLike {
  matchAll(options: { type: 'window'; includeUncontrolled: boolean }): Promise<readonly WindowClientLike[]>;
  openWindow(url: string): Promise<unknown>;
  claim(): Promise<void>;
}

interface ExtendableEventLike {
  waitUntil(p: Promise<unknown>): void;
}

export interface PushEventLike extends ExtendableEventLike {
  data: { json(): unknown } | null;
}

export interface NotificationClickEventLike extends ExtendableEventLike {
  notification: { data: unknown; close(): void };
}

/** A shown notification, as `registration.getNotifications` returns it. */
export interface ShownNotificationLike {
  tag?: string;
  close(): void;
}

export interface WorkerScopeLike {
  clients: ClientsLike;
  registration: {
    showNotification(title: string, options: NotificationSpec['options'] & { silent?: boolean }): Promise<void>;
    getNotifications?(filter?: { tag?: string }): Promise<readonly ShownNotificationLike[]>;
  };
  navigator?: { setAppBadge?(count?: number): Promise<void>; clearAppBadge?(): Promise<void>; userAgent?: string };
  /** CacheStorage: this worker keeps nothing in it, and clears whatever an older build may have left there. */
  caches?: { keys(): Promise<string[]>; delete(name: string): Promise<boolean> };
  skipWaiting(): Promise<void>;
  addEventListener(type: 'install' | 'activate', listener: (e: ExtendableEventLike) => void): void;
  addEventListener(type: 'push', listener: (e: PushEventLike) => void): void;
  addEventListener(type: 'notificationclick', listener: (e: NotificationClickEventLike) => void): void;
  addEventListener(type: 'message', listener: (e: { data: unknown }) => void): void;
}

/** What the page posts a waiting worker to take over now (`app-update.ts`, the Refresh button). */
export const SKIP_WAITING_MESSAGE = 'beagle-skip-waiting';

/**
 * A tap: an inbox already open is focused and told which item (it scrolls to it); otherwise one is opened at
 * `/m/#ref=…`.
 */
export async function openFromNotification(clients: ClientsLike, data: unknown): Promise<void> {
  const d = data && typeof data === 'object' ? (data as Record<string, unknown>) : {};
  const ref = typeof d.ref === 'string' ? d.ref : null;
  const url = urlForRef(ref);
  const open = await clients.matchAll({ type: 'window', includeUncontrolled: true });
  const inbox = open.find((c) => {
    try {
      return new URL(c.url).pathname.startsWith('/m');
    } catch {
      return false;
    }
  });
  if (inbox) {
    inbox.postMessage({ type: FOCUS_MESSAGE, ref });
    await inbox.focus();
    return;
  }
  await clients.openWindow(url);
}

/** The push kind that takes an item's notification back: it was answered on another client (`PushNotifier.ClearKind`). */
export const CLEAR_KIND = 'clear';
/** What a taken-back notification says, where the platform requires every push to show one. */
export const SETTLED_TEXT = 'Answered elsewhere';

/**
 * WebKit (iOS and macOS Safari) ends a push subscription whose pushes show nothing, so there a clear REPLACES the
 * item's notification with a silent "Answered elsewhere" under the same tag; everywhere else it simply closes it.
 */
export function mustShowOnEveryPush(userAgent: string | undefined): boolean {
  if (!userAgent) return false;
  return /AppleWebKit/.test(userAgent) && !/(Chrome|Chromium|Edg|Android)\//.test(userAgent);
}

/**
 * An item was settled on another client (the desktop, another window, another phone): close its notification by its
 * tag, set the badge to what still needs the user, and, where the platform demands a shown notification, leave a
 * silent one that says so.
 */
export async function clearPush(scope: WorkerScopeLike, payload: PushPayload, userAgent?: string): Promise<void> {
  const tag = payload.ref ?? `beagle-${payload.kind}`;
  const shown = (await scope.registration.getNotifications?.({ tag }).catch(() => [])) ?? [];
  for (const n of shown) if (!n.tag || n.tag === tag) n.close();
  const nav = scope.navigator;
  const badge = payload.count > 0 ? nav?.setAppBadge?.(payload.count) : (nav?.clearAppBadge?.() ?? nav?.setAppBadge?.(0));
  await Promise.resolve(badge).catch(() => {});
  if (mustShowOnEveryPush(userAgent)) {
    const n = notificationFor({ ...payload, kind: CLEAR_KIND });
    await scope.registration.showNotification(n.title, { ...n.options, body: SETTLED_TEXT, renotify: false, silent: true });
  }
}

/** A push: show it (a push that shows nothing would cost the subscription on iOS), and badge the count. */
export async function showPush(scope: WorkerScopeLike, raw: unknown): Promise<void> {
  const payload = parsePayload(raw);
  if (payload.kind === CLEAR_KIND) return clearPush(scope, payload, (scope as { navigator?: { userAgent?: string } }).navigator?.userAgent);
  const n = notificationFor(payload);
  const badge = scope.navigator?.setAppBadge && payload.kind !== 'test' ? scope.navigator.setAppBadge(payload.count).catch(() => {}) : null;
  await Promise.all([scope.registration.showNotification(n.title, n.options), badge]);
}

function jsonOf(e: PushEventLike): unknown {
  try {
    return e.data?.json() ?? null;
  } catch {
    return null;
  }
}

/** Empties CacheStorage: nothing in it is this worker's, so anything there can only be a stale page or bundle. */
export async function clearCaches(scope: WorkerScopeLike): Promise<void> {
  try {
    const names = (await scope.caches?.keys()) ?? [];
    await Promise.all(names.map((n) => scope.caches!.delete(n)));
  } catch {
    // Nothing to clear, or it could not be read: there is still nothing this worker serves from it.
  }
}

/**
 * Wires the worker's events. Nothing is cached and no fetch is intercepted (there is deliberately no `fetch`
 * listener): every navigation and every bundle goes to the network, where the host sends them `no-store`, so the
 * worker can never serve a stale shell (`app-update.ts`). A new worker takes over at once — it skips waiting on
 * install and claims open pages on activate — and clears any cache an older build left.
 */
export function installServiceWorker(scope: WorkerScopeLike): void {
  scope.addEventListener('install', () => {
    void scope.skipWaiting();
  });
  scope.addEventListener('activate', (e) => e.waitUntil(Promise.all([scope.clients.claim(), clearCaches(scope)])));
  scope.addEventListener('push', (e) => e.waitUntil(showPush(scope, jsonOf(e))));
  scope.addEventListener('notificationclick', (e) => {
    e.notification.close();
    e.waitUntil(openFromNotification(scope.clients, e.notification.data));
  });
  // A newer worker that is waiting (one installed while an older one still controlled a page) takes over when the
  // page's Refresh asks; the page then reloads onto the new build.
  scope.addEventListener('message', (e) => {
    const d = e.data && typeof e.data === 'object' ? (e.data as { type?: unknown }) : null;
    if (d?.type === SKIP_WAITING_MESSAGE) void scope.skipWaiting();
  });
}
