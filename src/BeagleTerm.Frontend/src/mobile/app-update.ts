/**
 * "Is there a newer build of the phone app?" — asked by Refresh (the header button and pull-to-refresh). An installed
 * PWA has no browser chrome and so no reload button; Refresh re-lists every host (the store's `refresh`) and, when the
 * host serves a newer build than the one running, moves onto it and says "Updated" once the new page is up.
 *
 * Two ways a build can be newer:
 *  - a service worker is WAITING (installed while an older one controls the page): it is told to take over
 *    (`SKIP_WAITING_MESSAGE`), and the page reloads when it does;
 *  - the shell the host serves now (`/m/`, fetched past every cache) loads a different entry script than this page
 *    did. The worker caches nothing, so the page's own bundle is the only thing that can be stale.
 *
 * Pure over an injected environment, so vitest drives it without a browser.
 */
/**
 * What the page posts a waiting worker to take over now. The worker's copy is `push-notify.ts`'s, and the two are
 * pinned equal by `app-update.test.ts`. It is not imported from there because anything the page shares with the
 * worker becomes a shared chunk, and the worker must be one classic script (`serviceWorkerChunkPlugin` in
 * vite.config.ts fails the build, and `mobile-import-boundary.test.ts` fails first).
 */
export const SKIP_WAITING_MESSAGE = 'beagle-skip-waiting';

export const UPDATED_FLAG = 'beagle.mobile.updated';
/** How long a waiting worker is given to take over before the page reloads anyway. */
export const TAKEOVER_WAIT_MS = 3000;

export interface RegistrationLike {
  waiting: { postMessage(message: unknown): void } | null;
  update(): Promise<unknown>;
}

type KV = Pick<Storage, 'getItem' | 'setItem' | 'removeItem'>;

export interface UpdateEnv {
  registration(): Promise<RegistrationLike | null>;
  /** The shell's HTML as the host serves it now, or null when it could not be read. */
  fetchShell(): Promise<string | null>;
  /** The URL path of the entry script this page loaded, or null when it cannot tell. */
  currentEntry(): string | null;
  /** Resolves once a new worker controls the page (or after `ms`). */
  controllerChanged(ms: number): Promise<void>;
  reload(): void;
  storage: KV | null;
}

export type UpdateCheck = 'current' | 'updating';

/** Moves onto a newer build if there is one: marks it (so the next page says "Updated") and reloads. */
export async function checkForUpdate(env: UpdateEnv): Promise<UpdateCheck> {
  let reg: RegistrationLike | null = null;
  try {
    reg = await env.registration();
    await reg?.update();
  } catch {
    // No worker, or the update check failed: the shell comparison below still applies.
  }
  if (reg?.waiting) {
    reg.waiting.postMessage({ type: SKIP_WAITING_MESSAGE });
    await env.controllerChanged(TAKEOVER_WAIT_MS);
    return go(env);
  }
  const entry = env.currentEntry();
  if (!entry) return 'current';
  let shell: string | null = null;
  try {
    shell = await env.fetchShell();
  } catch {
    shell = null;
  }
  // A shell that names no module script at all (an error page, a login wall) proves nothing.
  if (!shell || !/<script[^>]+type=["']?module/i.test(shell)) return 'current';
  return shell.includes(entry) ? 'current' : go(env);
}

function go(env: UpdateEnv): UpdateCheck {
  try {
    env.storage?.setItem(UPDATED_FLAG, '1');
  } catch {
    // Not remembered: the reload still happens, it just will not say "Updated".
  }
  env.reload();
  return 'updating';
}

/** Whether this page is the new build a Refresh moved onto (said once, then forgotten). */
export function takeUpdatedFlag(storage: KV | null): boolean {
  try {
    if (storage?.getItem(UPDATED_FLAG) !== '1') return false;
    storage.removeItem(UPDATED_FLAG);
    return true;
  } catch {
    return false;
  }
}

/** The browser's environment for `checkForUpdate`. */
export function browserUpdateEnv(): UpdateEnv {
  const sw = typeof navigator !== 'undefined' && 'serviceWorker' in navigator ? navigator.serviceWorker : null;
  return {
    registration: async () => ((await sw?.getRegistration('/m/')) as unknown as RegistrationLike | undefined) ?? null,
    fetchShell: async () => {
      const r = await fetch('/m/', { cache: 'no-store', credentials: 'same-origin' });
      return r.ok ? await r.text() : null;
    },
    currentEntry: () => {
      const el = document.querySelector<HTMLScriptElement>('script[type="module"][src]');
      if (!el) return null;
      try {
        return new URL(el.src, location.href).pathname;
      } catch {
        return null;
      }
    },
    controllerChanged: (ms) =>
      new Promise<void>((resolve) => {
        if (!sw) return resolve();
        const done = () => {
          sw.removeEventListener('controllerchange', done);
          clearTimeout(timer);
          resolve();
        };
        const timer = setTimeout(done, ms);
        sw.addEventListener('controllerchange', done);
      }),
    reload: () => location.reload(),
    storage: (() => {
      try {
        return sessionStorage;
      } catch {
        return null;
      }
    })()
  };
}
