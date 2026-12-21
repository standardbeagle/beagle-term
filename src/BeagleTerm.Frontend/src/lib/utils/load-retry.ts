/**
 * A part of the app that is loaded when first needed, asked for again when it did not arrive.
 *
 * The browser gives up every request in flight when the computer's network changes (Wi-Fi moves to another access
 * point, a laptop is docked: `net::ERR_NETWORK_CHANGED`), though the host it was asking is fine. The page's own
 * start-up files have the same protection in `public/load-guard.js`.
 */
export const LOAD_RETRY_MS: readonly number[] = [300, 1000, 3000];
/** While the browser says it is offline, the next try waits for it to come back, at most this long. */
export const LOAD_ONLINE_WAIT_MS = 30_000;

/** A module (or its stylesheet) that did not arrive, as Chromium, Firefox, WebKit and Vite say it. */
export function isLoadFailure(error: unknown): boolean {
  const message = error instanceof Error ? error.message : '';
  return /dynamically imported module|importing a module script failed|unable to preload css/i.test(message);
}

function pause(ms: number): Promise<void> {
  if (typeof navigator === 'undefined' || navigator.onLine !== false) return new Promise((r) => setTimeout(r, ms));
  return new Promise((resolve) => {
    const done = () => {
      clearTimeout(timer);
      removeEventListener('online', done);
      resolve();
    };
    const timer = setTimeout(done, LOAD_ONLINE_WAIT_MS);
    addEventListener('online', done);
  });
}

/** Runs `load`, again after each pause while the part does not arrive. Any other failure is the caller's at once. */
export async function loadWithRetry<T>(load: () => Promise<T>): Promise<T> {
  for (const ms of LOAD_RETRY_MS) {
    try {
      return await load();
    } catch (error) {
      if (!isLoadFailure(error)) throw error;
    }
    await pause(ms);
  }
  return load();
}
