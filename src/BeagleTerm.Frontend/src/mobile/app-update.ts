/**
 * The phone app keeps itself current (docs/design/web-client/DESIGN.md, "Updates"). An installed PWA has no browser
 * chrome and so no reload button, and a deploy should reach the phone without the user doing anything: it moves onto
 * a newer build by itself, at a moment it cannot cost the user anything, and says only "Updated".
 *
 * **What a build is.** The path of the entry script the shell loads (`/assets/mobile-<hash>.js`): Vite names it by
 * the content hash of the entry bundle. The page reads its own off its `<script type="module">`; the web host reads
 * the one it serves off `mobile.html` (`MobileBuild.cs`) and says it at `/m/version` and first on every socket
 * (`web:hello`). A host without `/m/version` (the dev server) is asked for its shell, and the same path read from it.
 *
 * **When it asks.** When the socket (re)connects — a deploy restarts the web host, so every deploy is a reconnect —
 * when the page comes back on screen, every {@link CHECK_INTERVAL_MS} while it is on screen, and on Refresh. Each ask
 * also has the service worker check for a newer worker (`registration.update()`).
 *
 * **When it moves.** At once when the page is idle: nothing typed in any field, no secure field, nothing being sent
 * (`update-holds.ts`), and — while the page is on screen — no field being typed in. Otherwise it waits, and looks
 * again whenever the user stops typing, a hold is released, or the page is hidden or shown. A draft always wins:
 * nothing is reloaded under typed text, ever. The route (which list, which terminal) and the scroll position are
 * kept across the reload (`RESUME_KEY`).
 *
 * **Loops.** Before reloading it records `{from, to}`. A page that comes back still on `from` while the host still
 * says `to` (a stale cache somewhere between) does not reload again for {@link COOLDOWN_MS}; it says "Update pending",
 * and Refresh then reloads past every cache (a fresh URL).
 *
 * Pure over an injected environment, so vitest drives it without a browser.
 */

import { hasPlanPage, type PlanPage } from '$lib/stores/plan-view.svelte';

/**
 * What the page posts a waiting worker to take over now. The worker's copy is `push-notify.ts`'s, and the two are
 * pinned equal by `app-update.test.ts`. It is not imported from there because anything the page shares with the
 * worker becomes a shared chunk, and the worker must be one classic script (`serviceWorkerChunkPlugin` in
 * vite.config.ts fails the build, and `mobile-import-boundary.test.ts` fails first).
 */
export const SKIP_WAITING_MESSAGE = 'beagle-skip-waiting';

/** The web host's answer to "which build do you serve?" (`MobileBuild.cs`). */
export const VERSION_PATH = '/m/version';
/** The first frame on a web host socket: `{build, builtAt}`. */
export const HELLO_TYPE = 'web:hello';

/** How often a page on screen asks, besides every reconnect and every return to the screen. */
export const CHECK_INTERVAL_MS = 15 * 60_000;
/** After a reload that did not land on the new build, how long before another is tried by itself. */
export const COOLDOWN_MS = 10 * 60_000;
/** Returns to the screen closer together than this ask once. */
export const VISIBLE_RECHECK_MS = 10_000;
/** While an update waits for the page to be idle, how often it looks again (a field emptied by code fires no event). */
export const SETTLE_POLL_MS = 3000;
/** How long "Updated" shows. */
export const UPDATED_SHOW_MS = 8000;

/** sessionStorage: the reload in flight, `{from, to, at}`. */
export const ATTEMPT_KEY = 'beagle.mobile.update-attempt';
/** sessionStorage: where the page was, for the page after the reload. */
export const RESUME_KEY = 'beagle.mobile.resume';
/** localStorage: the last build the host named with its time, so the page can show its own build's time. */
export const SEEN_KEY = 'beagle.mobile.build-seen';
/** The query parameter a past-every-cache reload adds (and the new page removes). */
export const BUST_PARAM = 'v';

export interface HostBuild {
  build: string;
  /** ISO time the host's build was written, or null when the host did not say. */
  builtAt: string | null;
}

export interface Attempt {
  from: string;
  to: string;
  at: number;
}

export type Decision = 'none' | 'reload' | 'wait' | 'pending';

/**
 * What to do about the host's build. Pure: the whole policy.
 * - nothing known, or the same build → nothing;
 * - this very move was tried within the cooldown and the page is still on the old build → "pending" (no loop);
 *   a manual Refresh is never held back by it;
 * - otherwise reload now when idle, else wait for idle.
 */
export function decide(input: {
  own: string | null;
  host: string | null;
  idle: boolean;
  attempt: Attempt | null;
  now: number;
  manual?: boolean;
}): Decision {
  const { own, host, idle, attempt, now, manual } = input;
  if (!own || !host || own === host) return 'none';
  if (!manual && attempt && attempt.from === own && attempt.to === host && now - attempt.at >= 0 && now - attempt.at < COOLDOWN_MS)
    return 'pending';
  return idle ? 'reload' : 'wait';
}

/** The entry script a shell's HTML loads, resolved as the page resolves its own (under `<base href="/">`). */
export function entryOf(html: string): string | null {
  for (const tag of html.match(/<script\b[^>]*>/gi) ?? []) {
    if (!/\btype\s*=\s*["']?module\b/i.test(tag)) continue;
    const m = /\bsrc\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s>]+))/i.exec(tag);
    const src = m ? (m[1] ?? m[2] ?? m[3] ?? '') : '';
    if (!src.trim()) continue;
    if (/^https?:\/\//i.test(src)) {
      try {
        return new URL(src).pathname;
      } catch {
        continue;
      }
    }
    let path = src.split(/[?#]/)[0];
    if (path.startsWith('./')) path = path.slice(1);
    if (!path.startsWith('/')) path = '/' + path;
    return path;
  }
  return null;
}

/** A build's short name for people: the entry's content hash (`/assets/mobile-Ab12Cd34.js` → `Ab12Cd34`). */
export function shortBuild(build: string | null): string {
  if (!build) return 'unknown';
  const base = (build.split('/').pop() ?? build).replace(/\.[a-z]+$/i, '');
  const dash = base.indexOf('-');
  return (dash >= 0 ? base.slice(dash + 1) : base).slice(0, 8) || base;
}

/** The host's `/m/version` body, made safe; null when it names no build. */
export function parseHostBuild(raw: unknown): HostBuild | null {
  const o = raw && typeof raw === 'object' ? (raw as Record<string, unknown>) : null;
  if (!o || typeof o.build !== 'string' || !o.build.startsWith('/') || o.build.length > 512) return null;
  return { build: o.build, builtAt: typeof o.builtAt === 'string' && !Number.isNaN(Date.parse(o.builtAt)) ? o.builtAt : null };
}

// ---- the page is idle --------------------------------------------------------------------------------------

const NOT_TEXT = new Set(['checkbox', 'radio', 'button', 'submit', 'reset', 'hidden', 'range', 'color', 'image']);

function isTextField(el: Element | null): boolean {
  if (!el) return false;
  if (el instanceof HTMLTextAreaElement) return true;
  if (el instanceof HTMLInputElement) return !NOT_TEXT.has(el.type) && el.type !== 'file';
  return el instanceof HTMLElement && el.isContentEditable;
}

/**
 * Nothing on the page an update could cost the user: no typed text in any field, no secure field, no file picked
 * and not yet sent, no hold (`update-holds.ts`), and — while the page is on screen — no text field focused (the
 * keyboard is up; the user is about to type).
 */
export function pageIsIdle(doc: Document, holds: number, visible: boolean): boolean {
  if (holds > 0) return false;
  for (const el of doc.querySelectorAll('input, textarea, [contenteditable]')) {
    if (el instanceof HTMLInputElement) {
      if (el.type === 'password') return false;
      if (el.type === 'file') {
        if (el.files?.length) return false;
        continue;
      }
      if (NOT_TEXT.has(el.type)) continue;
      if (el.value !== '') return false;
    } else if (el instanceof HTMLTextAreaElement) {
      if (el.value !== '') return false;
    } else if (el instanceof HTMLElement && el.isContentEditable && (el.textContent ?? '') !== '') {
      return false;
    }
  }
  return !(visible && isTextField(doc.activeElement));
}

// ---- the updater -------------------------------------------------------------------------------------------

export interface RegistrationLike {
  waiting: { postMessage(message: unknown): void } | null;
  update(): Promise<unknown>;
}

type KV = Pick<Storage, 'getItem' | 'setItem' | 'removeItem'>;

export interface UpdateEnv {
  /** This page's build (its entry script's path), or null when it cannot tell. */
  ownBuild(): string | null;
  /** The build the host serves now, asked past caches; `bust` adds a fresh query too. Null: unknown. */
  hostBuild(bust: boolean): Promise<HostBuild | null>;
  registration(): Promise<RegistrationLike | null>;
  isIdle(): boolean;
  /** Moves onto the host's build; `bust` is a query value that makes the page's URL one no cache has seen. */
  reload(bust: string | null): void;
  now(): number;
  /** sessionStorage: survives the reload, not the app's next launch. */
  session: KV | null;
  /** localStorage: survives the next launch. */
  local: KV | null;
}

/** What the phone shows of it: a dot, a chip, and the builds in Settings. */
export type UpdateStatus =
  /** Same build as the host, or nothing known. */
  | 'current'
  /** A newer build is there; it is applied as soon as the page is idle. */
  | 'ready'
  /** A reload did not land on the new build (a stale cache); not tried again until the cooldown or a Refresh. */
  | 'pending'
  /** This page is the new build it moved onto (shown briefly). */
  | 'updated';

export interface UpdateState {
  status: UpdateStatus;
  own: string | null;
  /** When this page's build was written, when the host has said (now or on an earlier launch). */
  ownBuiltAt: string | null;
  host: HostBuild | null;
}

export interface Updater {
  readonly state: UpdateState;
  /** Asks the host (and the service worker). `manual`: a Refresh — past every cache, and never held by the cooldown. */
  check(options?: { manual?: boolean }): Promise<UpdateStatus>;
  /** The host named its build unasked (`web:hello`). */
  consider(host: HostBuild | null): UpdateStatus;
  /** Something that may have made the page idle happened (typing stopped, a hold released, hidden/shown). */
  settle(): UpdateStatus;
  /** "Updated" has been shown long enough. */
  clearUpdated(): void;
  subscribe(listener: (state: UpdateState) => void): () => void;
}

function read<T>(kv: KV | null, key: string): T | null {
  try {
    const raw = kv?.getItem(key);
    return raw ? (JSON.parse(raw) as T) : null;
  } catch {
    return null;
  }
}

function write(kv: KV | null, key: string, value: unknown): void {
  try {
    if (value === null) kv?.removeItem(key);
    else kv?.setItem(key, JSON.stringify(value));
  } catch {
    // Not remembered: the move still happens, it just will not be recognised on the other side.
  }
}

export function createUpdater(env: UpdateEnv, hooks: { beforeReload?(): void } = {}): Updater {
  const own = env.ownBuild();
  const seen = read<HostBuild>(env.local, SEEN_KEY);
  const state: UpdateState = { status: 'current', own, ownBuiltAt: seen && seen.build === own ? seen.builtAt : null, host: null };
  const listeners = new Set<(s: UpdateState) => void>();
  let reloading = false;
  let manualPending = false;
  let inflight: Promise<UpdateStatus> | null = null;

  // Did the reload before this page land where it meant to?
  const attempt = read<Attempt>(env.session, ATTEMPT_KEY);
  if (attempt && own && attempt.to === own) {
    write(env.session, ATTEMPT_KEY, null);
    state.status = 'updated';
  }

  const emit = () => {
    for (const l of [...listeners]) l({ ...state });
  };

  const set = (status: UpdateStatus) => {
    if (state.status === status) return;
    state.status = status;
    emit();
  };

  function act(manual: boolean): UpdateStatus {
    if (reloading) return state.status;
    const host = state.host?.build ?? null;
    const decision = decide({ own, host, idle: env.isIdle(), attempt: read<Attempt>(env.session, ATTEMPT_KEY), now: env.now(), manual });
    switch (decision) {
      case 'none':
        manualPending = false;
        // Still "Updated" for its moment; anything else is current.
        if (state.status !== 'updated') set('current');
        return state.status;
      case 'pending':
        set('pending');
        return 'pending';
      case 'wait':
        manualPending ||= manual;
        set('ready');
        return 'ready';
      case 'reload': {
        if (!own || !host) return state.status; // decide() never reloads without both; this tells the compiler
        reloading = true;
        write(env.session, ATTEMPT_KEY, { from: own, to: host, at: env.now() } satisfies Attempt);
        try {
          hooks.beforeReload?.();
        } catch {
          // Where the page was is a nicety; the move matters more.
        }
        env.reload(manual ? `${shortBuild(host)}-${env.now().toString(36)}` : null);
        return 'ready';
      }
    }
  }

  function consider(host: HostBuild | null, manual = false): UpdateStatus {
    if (!host) return state.status;
    const changed = state.host?.build !== host.build || state.host?.builtAt !== host.builtAt;
    state.host = host;
    if (host.build === own && host.builtAt) {
      if (state.ownBuiltAt !== host.builtAt) {
        state.ownBuiltAt = host.builtAt;
        write(env.local, SEEN_KEY, host);
      }
    }
    if (changed) emit();
    return act(manual);
  }

  async function ask(manual: boolean): Promise<UpdateStatus> {
    try {
      const reg = await env.registration();
      await reg?.update();
      // A newer worker installed while an older one controlled the page: let it take over (it serves no pages, so
      // this needs no reload of its own).
      reg?.waiting?.postMessage({ type: SKIP_WAITING_MESSAGE });
    } catch {
      // No worker, or its check failed: the build comparison below still applies.
    }
    let host: HostBuild | null = null;
    try {
      host = await env.hostBuild(manual);
    } catch {
      host = null;
    }
    return consider(host, manual);
  }

  return {
    get state() {
      return { ...state };
    },
    check(options = {}) {
      const manual = options.manual ?? false;
      if (inflight && !manual) return inflight;
      const run = ask(manual).finally(() => {
        if (inflight === run) inflight = null;
      });
      inflight = run;
      return run;
    },
    consider: (host) => consider(host),
    settle() {
      if (state.status !== 'ready') return state.status;
      return act(manualPending);
    },
    clearUpdated() {
      if (state.status === 'updated') set('current');
    },
    subscribe(listener) {
      listeners.add(listener);
      return () => listeners.delete(listener);
    }
  };
}

/** Where the page was, so the page after a reload can go back there. */
export interface ResumePoint {
  view: 'inbox' | 'terminals' | 'chats';
  /** The terminal open in the terminal view, if one was. */
  opened: string | null;
  scrollTop: number;
  /** The planning page over the lists, if one was open. */
  plan?: { page: PlanPage; projectKey: string | null } | null;
}

export function saveResume(session: KV | null, point: ResumePoint): void {
  write(session, RESUME_KEY, point);
}

/** Where the page was before an update's reload (said once, then forgotten). */
export function takeResume(session: KV | null): ResumePoint | null {
  const p = read<ResumePoint>(session, RESUME_KEY);
  write(session, RESUME_KEY, null);
  if (!p || (p.view !== 'inbox' && p.view !== 'terminals' && p.view !== 'chats')) return null;
  return {
    view: p.view,
    opened: typeof p.opened === 'string' && p.opened ? p.opened : null,
    scrollTop: typeof p.scrollTop === 'number' && Number.isFinite(p.scrollTop) && p.scrollTop > 0 ? p.scrollTop : 0,
    plan: p.plan && hasPlanPage(p.plan.page) ? { page: p.plan.page, projectKey: typeof p.plan.projectKey === 'string' ? p.plan.projectKey : null } : null
  };
}

// ---- when it asks ------------------------------------------------------------------------------------------

export interface UpdateTriggers {
  /** The socket's state; `connected` (first or again) is a moment to ask. */
  onLink(handler: (status: string, reconnected: boolean) => void): () => void;
  /** The host's `web:hello` payload. */
  onHello(handler: (payload: unknown) => void): () => void;
  /** The page shown or hidden. */
  onVisibility(handler: (visible: boolean) => void): () => void;
  /** The user stopped typing or left a field, or a hold was released. */
  onActivity(handler: () => void): () => void;
  /** Calls `fn` every `ms`. */
  every(ms: number, fn: () => void): () => void;
  visible(): boolean;
  now(): number;
}

/** Connects an updater to the moments it asks and settles. Returns the function that disconnects it. */
export function wireUpdater(updater: Updater, t: UpdateTriggers): () => void {
  let lastAsked = -Infinity;
  const ask = () => {
    lastAsked = t.now();
    void updater.check().catch(() => {});
  };
  const offs = [
    t.onLink((status) => {
      if (status === 'connected') ask();
    }),
    t.onHello((payload) => {
      updater.consider(parseHostBuild(payload));
    }),
    t.onVisibility((visible) => {
      updater.settle();
      if (visible && t.now() - lastAsked >= VISIBLE_RECHECK_MS) ask();
    }),
    t.onActivity(() => {
      updater.settle();
    }),
    t.every(CHECK_INTERVAL_MS, () => {
      if (t.visible()) ask();
    }),
    // Nothing to do unless an update is waiting.
    t.every(SETTLE_POLL_MS, () => {
      updater.settle();
    })
  ];
  return () => {
    for (const off of offs) off();
  };
}

// ---- the browser -------------------------------------------------------------------------------------------

function storageOf(name: 'sessionStorage' | 'localStorage'): KV | null {
  try {
    return globalThis[name] ?? null;
  } catch {
    return null;
  }
}

/** This page's entry script path. In the dev server only, E2E may name a build (`window.__beagleMobileBuild`). */
function pageEntry(): string | null {
  if (import.meta.env.DEV) {
    const forced = (globalThis as { __beagleMobileBuild?: unknown }).__beagleMobileBuild;
    if (typeof forced === 'string' && forced) return forced;
  }
  const el = document.querySelector<HTMLScriptElement>('script[type="module"][src]');
  if (!el) return null;
  try {
    return new URL(el.src, location.href).pathname;
  } catch {
    return null;
  }
}

/** The browser's environment for {@link createUpdater}. */
export function browserUpdateEnv(holds: () => number): UpdateEnv {
  const sw = typeof navigator !== 'undefined' && 'serviceWorker' in navigator ? navigator.serviceWorker : null;
  const get = (path: string, bust: boolean) =>
    fetch(bust ? `${path}?t=${Date.now().toString(36)}` : path, { cache: 'no-store', credentials: 'same-origin' });
  return {
    ownBuild: pageEntry,
    async hostBuild(bust) {
      const r = await get(VERSION_PATH, bust);
      if (r.ok && (r.headers.get('content-type') ?? '').includes('json')) return parseHostBuild(await r.json());
      // No /m/version (the dev server, which answers with a page): the shell names its entry all the same.
      const shell = await get('/m/', bust);
      const entry = shell.ok ? entryOf(await shell.text()) : null;
      return entry ? { build: entry, builtAt: null } : null;
    },
    registration: async () => ((await sw?.getRegistration('/m/')) as unknown as RegistrationLike | undefined) ?? null,
    isIdle: () => pageIsIdle(document, holds(), document.visibilityState === 'visible'),
    reload(bust) {
      if (!bust) return location.reload();
      const url = new URL(location.href);
      url.searchParams.set(BUST_PARAM, bust);
      location.replace(url.toString());
    },
    now: () => Date.now(),
    session: storageOf('sessionStorage'),
    local: storageOf('localStorage')
  };
}

/** Removes a past-every-cache reload's query from the address, so it is not bookmarked or reloaded again. */
export function dropBustParam(): void {
  try {
    const url = new URL(location.href);
    if (!url.searchParams.has(BUST_PARAM)) return;
    url.searchParams.delete(BUST_PARAM);
    history.replaceState(history.state, '', url.pathname + url.search + url.hash);
  } catch {
    // Left in the address: harmless.
  }
}
