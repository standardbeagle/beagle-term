/**
 * The one owner of "put the keyboard in this desktop's center" — the foreground process's input:
 * a console's command input, a terminal's xterm, an agent chat's composer.
 *
 * Every way back to a desktop asks here: the rail and its lenses (Inbox, Projects) opening an item,
 * a dock card's Restore or Show, a desktop switch, an overlay or panel closing, Go To, the window
 * regaining focus. They used to each call the console's `focusInput()`, which is `display: none`
 * whenever a terminal or a chat is in front — so going back to an agent left focus on the body.
 *
 * A request is data, not a DOM call, because what it names is often not mounted yet: a chat is
 * moved into its pane after the foreground switch, and a docked terminal's block arrives only once
 * its session re-attaches. The desktop's Terminal serves requests for its own desktop
 * ({@link serveCenterFocus}): after mount, and again while the target is missing, until it lands,
 * the user moves focus elsewhere, or {@link CENTER_FOCUS_WAIT_MS} passes.
 *
 * It never steals: a request waits while a dialog is open, and is dropped when focus has moved
 * since it was made to somewhere other than the body or the center (`focusMovedSince`). A tmux
 * teammate pane opening is not a way back and does not ask, so the leader keeps the keyboard.
 */
import { tick, untrack } from 'svelte';
import {
  centerRootOf,
  focusIsIdle,
  focusMovedSince,
  modalOpen,
  type CenterFocusSpec,
  findCenterTarget
} from '$lib/utils/center-focus';

export const CENTER_FOCUS_WAIT_MS = 10_000;
export const CENTER_FOCUS_RETRY_MS = 120;

export interface CenterFocusRequest {
  readonly seq: number;
  readonly desktopId: string;
  /** Where focus was when it was asked; focus that has moved on from here is the user's. */
  readonly origin: Element | null;
  readonly at: number;
}

export type CenterFocusAttempt = 'done' | 'wait' | 'dropped';

export interface CenterFocusDeps {
  now: () => number;
  doc: () => Document | null;
}

const defaultDeps: CenterFocusDeps = {
  now: () => Date.now(),
  doc: () => (typeof document === 'undefined' ? null : document)
};

export function createCenterFocus(deps: CenterFocusDeps = defaultDeps) {
  let current = $state<CenterFocusRequest | null>(null);
  let seq = 0;
  let lastActiveDesktop: string | null | undefined;

  function request(desktopId: string | null | undefined): CenterFocusRequest | null {
    if (!desktopId) return null;
    const req: CenterFocusRequest = {
      seq: ++seq,
      desktopId,
      origin: deps.doc()?.activeElement ?? null,
      at: deps.now()
    };
    current = req;
    return req;
  }

  function settle(req: CenterFocusRequest): void {
    if (current === req) current = null;
  }

  /**
   * One try at `req` against a center: `root` is the desktop's center element, `spec` what its
   * front wants focused.
   */
  function attempt(req: CenterFocusRequest, root: Element | null, spec: CenterFocusSpec): CenterFocusAttempt {
    if (current !== req) return 'dropped';
    const doc = deps.doc();
    if (!doc || spec.kind === 'none' || deps.now() - req.at > CENTER_FOCUS_WAIT_MS) {
      settle(req);
      return 'dropped';
    }
    // A dialog first: focus inside one is the dialog's, not a sign the user went elsewhere.
    if (modalOpen(doc)) return 'wait';
    if (focusMovedSince(req.origin, doc.activeElement, root, doc)) {
      settle(req);
      return 'dropped';
    }
    const target = findCenterTarget(root, spec);
    if (!target) return 'wait';
    if (doc.activeElement !== target) target.focus({ preventScroll: true });
    if (doc.activeElement !== target) return 'wait';
    settle(req);
    return 'done';
  }

  return {
    get current() { return current; },
    request,
    settle,
    attempt,

    /**
     * The active desktop changed (a tab, Ctrl+Tab, Ctrl+1..9, a reattach, Go To). The new center
     * takes the keyboard when it was in a center — the one being left, now hidden — or nowhere.
     * Focus in the rail (arrowing through desktops) or a field stays where it is; an action that
     * also moves focus (opening a rail row) asks for itself.
     */
    noteActiveDesktop(desktopId: string | null): void {
      const prev = lastActiveDesktop;
      lastActiveDesktop = desktopId;
      if (prev === undefined || prev === desktopId || !desktopId) return;
      const doc = deps.doc();
      const active = doc?.activeElement ?? null;
      if (!doc || focusIsIdle(active, doc) || centerRootOf(active)) request(desktopId);
    },

    /**
     * The window got focus back (alt-tab). The browser restores a focused element by itself; when
     * there was none, the active desktop's center takes it. A field the user was in is restored by
     * the browser and never reaches here as idle.
     */
    noteWindowFocus(desktopId: string | null): void {
      const doc = deps.doc();
      if (!doc || !desktopId) return;
      if (focusIsIdle(doc.activeElement, doc)) request(desktopId);
    },

    /** Tests. */
    reset(): void {
      current = null;
      lastActiveDesktop = undefined;
    }
  };
}

export type CenterFocus = ReturnType<typeof createCenterFocus>;

export const centerFocus = createCenterFocus();

export interface CenterFocusServer {
  desktopId: () => string | null | undefined;
  /** Whether this desktop is the one on screen: a hidden center cannot take focus. */
  isActive: () => boolean;
  root: () => Element | null | undefined;
  spec: () => CenterFocusSpec;
}

/**
 * Serve requests for one desktop's center. Call from a component's script (it creates an effect):
 * on a request for this desktop it tries after the next tick and frame, then every
 * {@link CENTER_FOCUS_RETRY_MS} until the attempt lands or is dropped.
 */
export function serveCenterFocus(server: CenterFocusServer, store: CenterFocus = centerFocus): void {
  $effect(() => {
    const req = store.current;
    if (!req || req.desktopId !== server.desktopId() || !server.isActive()) return;
    let stopped = false;
    let timer: ReturnType<typeof setTimeout> | null = null;
    let frame: number | null = null;
    const run = () => {
      if (stopped) return;
      const outcome = untrack(() => store.attempt(req, server.root() ?? null, server.spec()));
      if (outcome === 'wait') timer = setTimeout(run, CENTER_FOCUS_RETRY_MS);
    };
    void tick().then(() => {
      if (stopped) return;
      if (typeof requestAnimationFrame === 'function') frame = requestAnimationFrame(() => { frame = null; run(); });
      else run();
    });
    return () => {
      stopped = true;
      if (timer !== null) clearTimeout(timer);
      if (frame !== null && typeof cancelAnimationFrame === 'function') cancelAnimationFrame(frame);
    };
  });
}
