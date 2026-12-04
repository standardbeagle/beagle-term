import { vi } from 'vitest';
import { HANG_MS } from './test-timeouts';

// vi.waitFor and vi.waitUntil give up after 1000ms unless told otherwise, so each of their ~120
// call sites was a one-second wall-clock limit: under a loaded runner an outcome that is merely
// late failed the test as if it were missing. A wait for an outcome takes the shared hang bound
// instead (see ./test-timeouts). An explicit timeout still wins; an explicit interval is kept.
type WaitOptions = number | { timeout?: number; interval?: number } | undefined;

function withHangBound(options: WaitOptions): { timeout?: number; interval?: number } {
  if (typeof options === 'number') return { timeout: options };
  return { ...options, timeout: options?.timeout ?? HANG_MS };
}

// Setup files run once per test file, and a reused vmThreads worker may hand every file the same
// `vi`: patch it once, never wrap the wrapper.
const PATCHED = Symbol.for('beagleterm.hangBoundWaits');
const patchable = vi as unknown as Record<symbol, boolean>;
const originalWaitFor = vi.waitFor.bind(vi);
const originalWaitUntil = vi.waitUntil.bind(vi);
if (!patchable[PATCHED]) try {
  (vi as { waitFor: typeof vi.waitFor }).waitFor = ((callback: Parameters<typeof vi.waitFor>[0], options?: WaitOptions) =>
    originalWaitFor(callback, withHangBound(options))) as typeof vi.waitFor;
  (vi as { waitUntil: typeof vi.waitUntil }).waitUntil = ((callback: Parameters<typeof vi.waitUntil>[0], options?: WaitOptions) =>
    originalWaitUntil(callback, withHangBound(options))) as typeof vi.waitUntil;
  patchable[PATCHED] = true;
} catch {
  // A vitest that makes vi read-only keeps its own default; the per-test timeout is still generous.
}
