import { flushSync } from 'svelte';
/** A source module that imports svelte: what a file's `vi.mock('svelte')` must reach. */
export function probeFlush(fn: () => void): void { flushSync(fn); }
