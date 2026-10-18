/**
 * Memoizes a dynamic `import()` so a heavy module is fetched and parsed once, on first use,
 * instead of at app start.
 *
 * A failed load is forgotten rather than cached: a rejected promise kept forever would make one
 * transient failure (a chunk request that lost a race with a rebuild, say) permanent for the life
 * of the page. The next caller tries again.
 */
export function lazyModule<T>(load: () => Promise<T>): () => Promise<T> {
  let pending: Promise<T> | null = null;
  return () =>
    (pending ??= load().catch((error: unknown) => {
      pending = null;
      throw error;
    }));
}

/** A load failure as a message for the user; never empty. */
export function describeLoadError(error: unknown): string {
  const message = error instanceof Error ? error.message : String(error ?? '');
  return message.trim() || 'unknown error';
}
