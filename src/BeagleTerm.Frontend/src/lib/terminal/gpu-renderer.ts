/**
 * A live terminal draws with xterm's WebGL renderer; everything else keeps the DOM renderer.
 *
 * The DOM renderer left stale pixels behind under Claude Code's streaming output: the first two
 * cells of some rows kept an old frame while the rest of the row moved on. It was never the
 * buffer — copying the row gave the right text, and the selection highlight (which xterm paints
 * AFTER the rows, as a translucent overlay) did not reach those cells, so what showed there was
 * above everything xterm draws: pixels WebView2 had not repainted. A resize hid it by rebuilding
 * every row. Drawing into one canvas takes the browser's paint invalidation out of the picture.
 *
 * A WebGL context is a scarce, page-wide resource (Chromium keeps ~16 and drops the oldest past
 * that), so it is held only while it buys something: a finished block hands its context back
 * (`release`), a replayed record never takes one, and a lost context falls back to the DOM
 * renderer rather than leaving a blank terminal.
 *
 * Kept free of `@xterm/*` imports so it can be unit-tested (AGENTS.md: no unit test may import
 * the emulator).
 */

interface Disposable {
  dispose(): void;
}

/** The part of `WebglAddon` used here. */
export interface GpuAddon extends Disposable {
  onContextLoss(listener: () => void): Disposable;
}

export interface GpuRenderer {
  /** Whether the terminal is drawing with WebGL right now. */
  readonly active: boolean;
  /** Go back to the DOM renderer and free the context. Safe to call more than once. */
  release(): void;
}

/**
 * Under automation in a dev build, terminals keep the DOM renderer: the E2E suite reads terminal
 * text out of the DOM (`toContainText` on `.xterm`), which a canvas does not have. A spec that is
 * about the GPU renderer opts back in with `window.__beagleGpuTerminals = true`. Production never
 * consults any of this.
 */
export function gpuRendererAllowed(): boolean {
  if (!import.meta.env.DEV) return true;
  if (typeof navigator === 'undefined' || !navigator.webdriver) return true;
  return (globalThis as { __beagleGpuTerminals?: unknown }).__beagleGpuTerminals === true;
}

/**
 * Loads the WebGL renderer onto an opened terminal. A browser without WebGL2 throws from
 * `loadAddon`; the terminal then simply stays on the DOM renderer.
 */
export function attachGpuRenderer<A extends GpuAddon>(
  // A is the addon's own type (inferred from `create`), so xterm's `loadAddon(ITerminalAddon)` fits.
  terminal: { loadAddon(addon: NoInfer<A>): void },
  create: (() => A) | undefined,
  allowed: boolean = gpuRendererAllowed()
): GpuRenderer {
  let addon: A | undefined;
  let lossSubscription: Disposable | undefined;

  const release = (): void => {
    const current = addon;
    if (!current) return;
    addon = undefined;
    lossSubscription?.dispose();
    lossSubscription = undefined;
    // Disposing the addon puts xterm back on its DOM renderer.
    try {
      current.dispose();
    } catch (err) {
      console.warn('[pty] releasing the WebGL renderer failed', err);
    }
  };

  if (allowed && create) {
    try {
      const candidate = create();
      lossSubscription = candidate.onContextLoss(release);
      terminal.loadAddon(candidate);
      addon = candidate;
    } catch (err) {
      lossSubscription?.dispose();
      lossSubscription = undefined;
      console.warn('[pty] WebGL renderer unavailable, using the DOM renderer', err);
    }
  }

  return {
    get active() {
      return addon !== undefined;
    },
    release
  };
}
