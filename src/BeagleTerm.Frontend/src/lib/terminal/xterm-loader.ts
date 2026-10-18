import { lazyModule } from '$lib/utils/lazy-module';

/**
 * The terminal emulator, loaded on first use.
 *
 * xterm, its addons and its stylesheet are the largest thing the app needs that the first screen
 * does not: nothing draws a terminal until a PTY command runs. A terminal awaits `loadXterm()`
 * before it is constructed, and nothing is spawned or attached until it exists, so output can
 * never arrive for a terminal that is not there yet — and the process store holds output that
 * precedes its subscriber anyway (`processStore.onOutput`).
 *
 * Memoized: one fetch, one parse. A failed load is forgotten, so the next terminal retries it.
 * Vite resolves the import only after the chunk's stylesheet has loaded, so a terminal is never
 * opened, and its cells measured, against unstyled DOM.
 */
export type XtermModule = typeof import('./xterm');

export const loadXterm: () => Promise<XtermModule> = lazyModule(() => import('./xterm'));
