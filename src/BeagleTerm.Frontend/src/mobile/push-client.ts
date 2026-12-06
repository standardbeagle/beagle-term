/**
 * The page's side of Web Push (DESIGN.md "Push (W6)"): register the worker, and turn notifications on or off for
 * this device against the web host's `/api/push*` (W3-contract.md §2.4). The browser's permission prompt is asked
 * only from a tap (`enable` must be called straight from the click handler — iOS refuses a prompt that is not), and
 * on iOS only once the page runs from the Home Screen (16.4+), where `PushManager` exists.
 *
 * Nothing here may be imported by the service worker, nor import `push-notify.ts`: the worker is bundled alone
 * (vite.config.ts), and a module both reached would be split into a shared chunk the classic worker cannot load.
 * The two constants they share are kept in step by `push-notify.test.ts`.
 */

/** What the page hears from the worker when a notification is tapped while it is open (`push-notify.ts`). */
export const FOCUS_MESSAGE = 'beagle:focus-ref';
export const WORKER_URL = '/m/sw.js';
export const WORKER_SCOPE = '/m/';

/** The item a `/m/#ref=…` URL names, or null (`push-notify.ts` builds these URLs). */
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

/**
 * Where this device stands:
 * - `unsupported`: this browser has no Web Push;
 * - `install`: iOS in a browser tab — add the page to the Home Screen first;
 * - `denied`: the user refused notifications in the browser's settings;
 * - `off` / `on` / `failing` (on, but the last push did not land).
 */
export type PushState = 'unsupported' | 'install' | 'denied' | 'off' | 'on' | 'failing';

export interface PushStatus {
  state: PushState;
  includeName: boolean;
}

interface ServerPush {
  publicKey: string;
  subscribed: boolean;
  includeName: boolean;
  state: 'none' | 'subscribed' | 'failing';
}

interface SubscriptionLike {
  endpoint: string;
  options?: { applicationServerKey?: ArrayBuffer | null };
  toJSON(): { endpoint?: string; keys?: Record<string, string> };
  unsubscribe(): Promise<boolean>;
}

interface RegistrationLike {
  pushManager: {
    getSubscription(): Promise<SubscriptionLike | null>;
    subscribe(options: { userVisibleOnly: boolean; applicationServerKey: Uint8Array }): Promise<SubscriptionLike>;
  };
  getNotifications?(): Promise<Array<{ close(): void }>>;
}

/** What the client needs of the browser: a seam, so vitest runs it without one. */
export interface PushEnv {
  fetch: (url: string, init?: RequestInit) => Promise<Response>;
  /** Null when the browser has no service workers. */
  serviceWorker: {
    register(url: string, options: { scope: string }): Promise<unknown>;
    ready: Promise<RegistrationLike>;
    addEventListener?(type: 'message', listener: (e: { data: unknown }) => void): void;
  } | null;
  hasPushManager: boolean;
  /** Null when there is no Notification API. */
  notification: { permission: NotificationPermission; requestPermission(): Promise<NotificationPermission> } | null;
  /** An iPhone or iPad, where push needs the Home Screen app. */
  isIos: boolean;
  standalone: boolean;
  clearAppBadge?: () => Promise<void>;
}

export function browserEnv(): PushEnv {
  const nav = typeof navigator === 'undefined' ? undefined : (navigator as Navigator & { standalone?: boolean });
  const sw = nav && 'serviceWorker' in nav ? (nav.serviceWorker as unknown as PushEnv['serviceWorker']) : null;
  const ua = nav?.userAgent ?? '';
  return {
    fetch: (url, init) => fetch(url, init),
    serviceWorker: sw,
    hasPushManager: typeof window !== 'undefined' && 'PushManager' in window,
    notification: typeof Notification === 'undefined' ? null : Notification,
    isIos: /iPhone|iPad|iPod/.test(ua) || (/Macintosh/.test(ua) && (nav?.maxTouchPoints ?? 0) > 1),
    standalone: nav?.standalone === true || (typeof matchMedia === 'function' && matchMedia('(display-mode: standalone)').matches),
    clearAppBadge: nav && 'clearAppBadge' in nav ? () => (nav as Navigator & { clearAppBadge(): Promise<void> }).clearAppBadge() : undefined
  };
}

export function base64UrlToBytes(s: string): Uint8Array {
  const b64 = s.replace(/-/g, '+').replace(/_/g, '/') + '='.repeat((4 - (s.length % 4)) % 4);
  const bin = atob(b64);
  const out = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
  return out;
}

function sameKey(a: ArrayBuffer | null | undefined, b: Uint8Array): boolean {
  if (!a) return false;
  const x = new Uint8Array(a);
  return x.length === b.length && x.every((v, i) => v === b[i]);
}

export class PushError extends Error {}

export function createPushClient(env: PushEnv = browserEnv()) {
  const supported = () => env.serviceWorker !== null && env.notification !== null && env.hasPushManager;

  async function api<T>(path: string, body?: unknown): Promise<T> {
    const res = await env.fetch(path, {
      method: body === undefined ? 'GET' : 'POST',
      credentials: 'same-origin',
      headers: body === undefined ? undefined : { 'Content-Type': 'application/json' },
      body: body === undefined ? undefined : JSON.stringify(body)
    });
    const json = (await res.json().catch(() => ({}))) as T & { error?: string };
    if (!res.ok) throw new PushError(json.error ?? `http-${res.status}`);
    return json;
  }

  const fromServer = (s: ServerPush): PushStatus => ({
    state: !s.subscribed ? 'off' : s.state === 'failing' ? 'failing' : 'on',
    includeName: s.includeName
  });

  async function subscribe(server: ServerPush, includeName: boolean): Promise<PushStatus> {
    const reg = await env.serviceWorker!.ready;
    const key = base64UrlToBytes(server.publicKey);
    let sub = await reg.pushManager.getSubscription();
    // A subscription made for another key (the host made a new one) cannot be used: replace it.
    if (sub && !sameKey(sub.options?.applicationServerKey, key)) {
      await sub.unsubscribe().catch(() => false);
      sub = null;
    }
    sub ??= await reg.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: key });
    const json = sub.toJSON();
    return fromServer(await api<ServerPush>('/api/push/subscribe', { endpoint: json.endpoint ?? sub.endpoint, keys: json.keys, includeName }));
  }

  return {
    /** Registers the worker (harmless where push is unsupported; it then does nothing). */
    async register(): Promise<void> {
      if (!env.serviceWorker) return;
      await env.serviceWorker.register(WORKER_URL, { scope: WORKER_SCOPE });
    },

    /**
     * Where this device stands. A device the user already allowed whose subscription the host no longer has (a new
     * host key, a push service that dropped it) is subscribed again quietly: permission was given, nothing is asked.
     */
    async status(): Promise<PushStatus> {
      if (!supported()) return { state: env.isIos && !env.standalone ? 'install' : 'unsupported', includeName: false };
      const server = await api<ServerPush>('/api/push');
      if (env.notification!.permission === 'denied') return { state: 'denied', includeName: server.includeName };
      if (env.notification!.permission === 'granted' && !server.subscribed) {
        const reg = await env.serviceWorker!.ready;
        // Only when this browser still holds a subscription: one the user turned off stays off.
        if (await reg.pushManager.getSubscription()) return subscribe(server, server.includeName).catch(() => fromServer(server));
      }
      return fromServer(server);
    },

    /**
     * Turns notifications on. MUST be called directly from a tap: the permission prompt is the first thing it does.
     */
    async enable(includeName: boolean): Promise<PushStatus> {
      if (!supported()) throw new PushError(env.isIos && !env.standalone ? 'install' : 'unsupported');
      const permission = await env.notification!.requestPermission();
      if (permission !== 'granted') return { state: permission === 'denied' ? 'denied' : 'off', includeName };
      const server = await api<ServerPush>('/api/push');
      return subscribe(server, includeName);
    },

    async setIncludeName(includeName: boolean): Promise<PushStatus> {
      return fromServer(await api<ServerPush>('/api/push/settings', { includeName }));
    },

    async disable(): Promise<PushStatus> {
      if (env.serviceWorker) {
        const reg = await env.serviceWorker.ready;
        const sub = await reg.pushManager.getSubscription();
        await sub?.unsubscribe().catch(() => false);
      }
      return fromServer(await api<ServerPush>('/api/push/unsubscribe', {}));
    },

    /** The inbox is on screen: what the notifications said is in front of the user now. */
    async clearShown(): Promise<void> {
      await env.clearAppBadge?.().catch(() => {});
      if (!env.serviceWorker) return;
      const reg = await env.serviceWorker.ready;
      for (const n of (await reg.getNotifications?.()) ?? []) n.close();
    },

    /** A tap on a notification while the inbox is open: the worker names the item. */
    onFocusRequest(handler: (ref: string | null) => void): void {
      env.serviceWorker?.addEventListener?.('message', (e) => {
        const d = e.data && typeof e.data === 'object' ? (e.data as Record<string, unknown>) : null;
        if (d?.type === FOCUS_MESSAGE) handler(typeof d.ref === 'string' ? d.ref : null);
      });
    }
  };
}

export type PushClient = ReturnType<typeof createPushClient>;

/** What the phone says for each state. */
export const PUSH_WORDS: Record<PushState, string> = {
  unsupported: 'This browser cannot show notifications from BeagleTerm.',
  install: 'To get notifications on an iPhone, add this page to your Home Screen (Share › Add to Home Screen), then open it from there.',
  denied: 'Notifications are blocked for this page. Allow them in your browser’s settings.',
  off: 'Get a notification when an agent needs you.',
  on: 'Notifications are on.',
  failing: 'Notifications are on, but the last one could not be delivered.'
};
