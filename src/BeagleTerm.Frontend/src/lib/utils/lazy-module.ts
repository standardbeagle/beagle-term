import { loadWithRetry } from './load-retry';

/**
 * Memoizes a dynamic `import()` so a heavy module is fetched and parsed once, on first use,
 * instead of at app start.
 *
 * A failed load is forgotten rather than cached: a rejected promise kept forever would make one
 * transient failure (a chunk request that lost a race with a rebuild, say) permanent for the life
 * of the page. The next caller tries again. A part that did not arrive is first asked for again by
 * itself ({@link loadWithRetry}).
 */
export function lazyModule<T>(load: () => Promise<T>): () => Promise<T> {
  let pending: Promise<T> | null = null;
  return () => {
    if (pending) return pending;
    const started = loadWithRetry(load).catch((error: unknown) => {
      pending = null;
      throw error;
    });
    pending = started;
    inFlight.add(started);
    const settled = () => inFlight.delete(started);
    started.then(settled, settled);
    return started;
  };
}

/** Loads started and not yet settled. Holds each only until it settles. */
const inFlight = new Set<Promise<unknown>>();

/**
 * Waits, at most `boundMs`, for every load still in flight. For the unit tests' setup file
 * (src/test-setup/settle-lazy-loads.ts): a component that starts a load on mount (AiChat's
 * markdown renderer) and a test that ends before it lands left the import outstanding as its file
 * finished, and the vitest worker then sat ~60s before it took the next file.
 */
export async function settleLazyLoads(boundMs: number): Promise<void> {
  if (inFlight.size === 0) return;
  let timer: ReturnType<typeof setTimeout> | undefined;
  await Promise.race([
    Promise.allSettled([...inFlight]),
    new Promise<void>((resolve) => { timer = setTimeout(resolve, boundMs); }),
  ]);
  clearTimeout(timer);
}

/** A load failure as a message for the user; never empty. */
export function describeLoadError(error: unknown): string {
  const message = error instanceof Error ? error.message : String(error ?? '');
  return message.trim() || 'unknown error';
}
