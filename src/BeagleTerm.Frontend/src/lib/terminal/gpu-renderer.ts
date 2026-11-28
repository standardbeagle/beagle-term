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
 * that), so it is held only while it buys something: a live terminal out of sight hands it back
 * and takes it again when it is seen (`createGpuVisibility`), a finished block hands it back for
 * good, a replayed record never takes one, and a lost context falls back to the DOM renderer
 * rather than leaving a blank terminal.
 *
 * On top of that the page keeps a BUDGET (`MAX_GPU_CONTEXTS`, below Chromium's limit): a desktop
 * tiled with a dozen live panes, plus a docked panel or two, must not be the thing that makes
 * Chromium drop the oldest context. A terminal that finds the budget spent draws with the DOM
 * renderer and waits; the first context handed back goes to the longest waiter.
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
  /**
   * Take a context again after `release`. A no-op while active, when WebGL is not allowed or
   * unavailable, and after the context has been lost `MAX_CONTEXT_LOSSES` times: a GPU that keeps
   * dropping it would otherwise swap renderers every time the terminal scrolls into view.
   */
  acquire(): void;
}

/** Context losses after which a terminal stays on the DOM renderer. */
export const MAX_CONTEXT_LOSSES = 2;

/**
 * WebGL contexts the page's terminals may hold at once. Chromium keeps ~16 page-wide and silently
 * drops the oldest past that; the margin is for everything else on the page that draws with WebGL.
 */
export const MAX_GPU_CONTEXTS = 12;

/** A page-wide count of held contexts, with a queue of terminals waiting for one. */
export interface GpuBudget {
  /** Take a context if one is free. */
  tryTake(): boolean;
  /** Hand one back; the longest waiter (if any) is called to take it. */
  give(): void;
  /** Be called when a context frees up. Returns the cancel. */
  wait(retry: () => void): () => void;
  readonly held: number;
}

export function createGpuBudget(limit: number = MAX_GPU_CONTEXTS): GpuBudget {
  let held = 0;
  const waiters: Array<() => void> = [];
  return {
    tryTake() {
      if (held >= limit) return false;
      held++;
      return true;
    },
    give() {
      if (held > 0) held--;
      const next = waiters.shift();
      if (next) next();
    },
    wait(retry) {
      if (!waiters.includes(retry)) waiters.push(retry);
      return () => {
        const i = waiters.indexOf(retry);
        if (i >= 0) waiters.splice(i, 1);
      };
    },
    get held() {
      return held;
    }
  };
}

/** The page's budget, shared by every terminal. */
export const pageGpuBudget: GpuBudget = createGpuBudget();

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
  allowed: boolean = gpuRendererAllowed(),
  budget: GpuBudget = pageGpuBudget
): GpuRenderer {
  let addon: A | undefined;
  let lossSubscription: Disposable | undefined;
  let losses = 0;
  /** Set while queued for a context the budget did not have. */
  let cancelWait: (() => void) | undefined;

  const release = (): void => {
    cancelWait?.();
    cancelWait = undefined;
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
    budget.give();
  };

  /** Set when loading failed outright (no WebGL2): asking again cannot succeed. */
  let unavailable = false;

  const acquire = (): void => {
    if (addon || unavailable || !allowed || !create || losses >= MAX_CONTEXT_LOSSES) return;
    if (!budget.tryTake()) {
      // Spent: stay on the DOM renderer and take the next context handed back.
      cancelWait ??= budget.wait(retry);
      return;
    }
    cancelWait?.();
    cancelWait = undefined;
    try {
      const candidate = create();
      lossSubscription = candidate.onContextLoss(() => {
        losses++;
        release();
      });
      terminal.loadAddon(candidate);
      addon = candidate;
    } catch (err) {
      lossSubscription?.dispose();
      lossSubscription = undefined;
      unavailable = true;
      budget.give();
      console.warn('[pty] WebGL renderer unavailable, using the DOM renderer', err);
    }
  };
  function retry(): void {
    cancelWait = undefined;
    acquire();
  }

  acquire();

  return {
    get active() {
      return addon !== undefined;
    },
    release,
    acquire
  };
}

/**
 * When a live terminal holds its context: from the moment it is seen until it has been out of sight
 * for `releaseDelayMs`. The delay is what keeps a quick desktop switch or a scroll past from
 * rebuilding the glyph atlas twice; holding a context for a terminal nobody can see is what pushes
 * a visible one past Chromium's limit. `retire` is final — an exited block gives its context back
 * and is never redrawn by WebGL again.
 */
export interface GpuVisibility {
  /** The terminal's container entered (true) or left (false) the screen. */
  setVisible(visible: boolean): void;
  /** Release now and ignore everything after. */
  retire(): void;
  /** Cancel a pending release without touching the renderer (component teardown). */
  dispose(): void;
}

export interface GpuVisibilityTimers {
  set(fn: () => void, ms: number): unknown;
  clear(handle: unknown): void;
}

const browserTimers: GpuVisibilityTimers = {
  set: (fn, ms) => setTimeout(fn, ms),
  clear: (handle) => clearTimeout(handle as ReturnType<typeof setTimeout>)
};

export const GPU_RELEASE_DELAY_MS = 5_000;

export function createGpuVisibility(
  renderer: Pick<GpuRenderer, 'acquire' | 'release'>,
  releaseDelayMs: number = GPU_RELEASE_DELAY_MS,
  timers: GpuVisibilityTimers = browserTimers
): GpuVisibility {
  let pending: unknown = null;
  let done = false;

  const cancel = () => {
    if (pending === null) return;
    timers.clear(pending);
    pending = null;
  };

  return {
    setVisible(visible) {
      if (done) return;
      if (visible) {
        cancel();
        renderer.acquire();
      } else if (pending === null) {
        pending = timers.set(() => {
          pending = null;
          if (!done) renderer.release();
        }, releaseDelayMs);
      }
    },
    retire() {
      if (done) return;
      done = true;
      cancel();
      renderer.release();
    },
    dispose() {
      done = true;
      cancel();
    }
  };
}
