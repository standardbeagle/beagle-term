/** The inline terminals' focus, full screen and refits, and the command bar that makes room for them. */
import { tick, untrack } from 'svelte';
import { hasLivePty } from '$lib/stores/desktop-executions';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { dockStore } from '$lib/stores/dock.svelte';
import type { SpawnedLaunch } from '$lib/stores/launch';
import { ptyFillRequest } from '$lib/stores/pty-fill-request.svelte';
import { getDesktopLifecycle } from '$lib/utils/desktop-lifecycle';
import { frontKindOf } from '$lib/utils/placeholder';
import type { TerminalView } from './terminal-view.svelte';

export interface FullScreenDeps {
  /** A card of the console's list has the focus. */
  cardFocused(executionId: string): void;
}

export function createFullScreen(term: TerminalView, deps: FullScreenDeps) {
  // Inline PTY focus and fullscreen tracking
  let focusedPtyExecutionId = $state<string | null>(null);
  let fullscreenExecutionId = $state<string | null>(null);
  let ptyRefreshToken = $state(0);

  // Bump refresh token when desktop becomes visible so inline PTY terminals
  // refit their dimensions and repaint after being in a display:none container.
  const desktopLifecycle = getDesktopLifecycle();
  $effect(() => desktopLifecycle?.onShow(() => {
    ptyRefreshToken++;
  }) ?? undefined);

  // A parked terminal was laid out at zero size; when its process comes back to the foreground,
  // refit it (the same nudge a desktop switch gives).
  let lastForeground: string | null | undefined;
  $effect(() => {
    const fg = term.desktopId
      ? (desktopStore.desktops.find((d) => d.id === term.desktopId)?.foregroundProcessId ?? null)
      : desktopStore.activeForegroundProcess?.id ?? null;
    if (lastForeground !== undefined && fg !== lastForeground) {
      tick().then(() => { ptyRefreshToken++; });
    }
    lastForeground = fg;
  });

  // Full screen is a view of a block on screen. When its process leaves the front the block is
  // parked (display:none), and a full-screen id left behind kept the command bar hidden over a
  // transcript that had no terminal in it.
  $effect(() => {
    const id = fullscreenExecutionId;
    if (id === null) return;
    if (!term.renderedExecutions.some((r) => r.execution.id === id && !r.parked)) {
      untrack(() => { fullscreenExecutionId = null; });
    }
  });

  // A split coming up ends full screen. A docked terminal in front fills by itself; when a split
  // brings it out of the dock beside a new pane (a tmux split-window, its own Split), staying full
  // screen covered the new pane — and a terminal that fills its pane has no Standard button to leave.
  let lastSplitActive: boolean | undefined;
  $effect(() => {
    const active = term.splitActive;
    if (active && lastSplitActive === false && untrack(() => fullscreenExecutionId) !== null) {
      untrack(() => { fullscreenExecutionId = null; ptyRefreshToken++; });
    }
    lastSplitActive = active;
  });

  // A terminal process brought up from the dock fills the area (pty-fill-request.svelte.ts): its
  // live terminal goes full screen once it is mounted in front.
  //
  // "Not mounted yet" is not "has no terminal". After a reload a docked terminal's block arrives
  // only once its session is re-attached, which can be seconds after the card is clicked; the
  // request used to be dropped on the first look, so the terminal came up as a 300px inline block
  // and filled only on a second activation. So the request waits while its process stays in
  // front, and is dropped when the process leaves the front or after FILL_WAIT_MS — a process
  // with no live terminal (it exited) must not go full screen later out of nowhere.
  const FILL_WAIT_MS = 30_000;
  /** The request whose process has been in front at least once (plain: compared, never rendered). */
  let fillSeenInFront: typeof ptyFillRequest.current = null;
  $effect(() => {
    const req = ptyFillRequest.current;
    if (!req || !term.desktopId || req.desktopId !== term.desktopId) return;
    const live = term.renderedExecutions.filter(
      (r) => r.processId === req.processId && !r.parked && hasLivePty(r.execution));
    if (live.length === 0) {
      // The foreground switch lands in the same flush as the request, so look once it has.
      if (term.foregroundId !== req.processId) {
        if (fillSeenInFront === req) untrack(() => ptyFillRequest.settle(req));
        return;
      }
      fillSeenInFront = req;
      const timer = setTimeout(() => ptyFillRequest.settle(req), FILL_WAIT_MS);
      return () => clearTimeout(timer);
    }
    const target = live[live.length - 1].execution.id;
    untrack(() => {
      ptyFillRequest.settle(req);
      if (fullscreenExecutionId !== target) {
        fullscreenExecutionId = target;
        ptyRefreshToken++;
      }
    });
  });

  // A docked terminal in front fills, whatever put it there. Bringing a docked process to the
  // front undocks it now (foregroundProcess), so this is what is left: a desktop whose only
  // process is docked keeps it in front, and a restore can come up with a docked front — either
  // was a 300px inline block until the user clicked its card. Asked once per arrival in front —
  // leaving full screen by hand is not undone — and again whenever the dock list lands later (it
  // is a persisted preference, loaded after the layout).
  let fillAskedFor: string | null = null;
  $effect(() => {
    const fg = term.foregroundId;
    if (!term.desktopId || !fg) { fillAskedFor = null; return; }
    if (fillAskedFor !== null && fillAskedFor !== fg) fillAskedFor = null;
    const proc = term.desktopForSplit?.processes.find((p) => p.id === fg);
    if (proc?.type !== 'pty' || term.splitActive || !dockStore.isDocked(term.desktopId, fg)) return;
    if (fillAskedFor === fg) return;
    fillAskedFor = fg;
    const pending = untrack(() => ptyFillRequest.current);
    if (pending?.desktopId !== term.desktopId || pending.processId !== fg) {
      untrack(() => ptyFillRequest.request(term.desktopId!, fg));
    }
  });

  function handlePtyFocus(executionId: string) {
    focusedPtyExecutionId = executionId;
    deps.cardFocused(executionId);
  }

  /**
   * Focus has left an inline terminal (InlinePtyTerminal reports real focusout). It does not
   * refocus the command input: that was right only while Escape was the way out of a terminal,
   * and Escape now belongs to the program. Focus is already wherever the user moved it.
   */
  function handlePtyBlur() {
    focusedPtyExecutionId = null;
  }

  /*
   * The command bar goes away while an xterm owns the whole view — a fullscreen inline terminal,
   * or a PTY tile in front (whose keys all belong to the program; the bar could only sit there
   * disabled, saying "a terminal is in front"). It stays MOUNTED: its subscriptions, focus target
   * and per-desktop state survive, and it is back the moment the view is not single-terminal.
   */
  const inputHiddenNow = $derived.by(() => {
    if (fullscreenExecutionId !== null) return true;
    const desktop = term.desktopId
      ? desktopStore.desktops.find((d) => d.id === term.desktopId)
      : desktopStore.desktops.find((d) => d.id === desktopStore.activeDesktopId);
    const fg = desktop?.foregroundProcessId ? desktop.processes.find((p) => p.id === desktop.foregroundProcessId) : null;
    // A tile, a chat and a page each take their own keys (a chat has its own composer, a page its
    // address bar).
    const front = frontKindOf(fg);
    return front === 'terminal' || front === 'chat' || front === 'page';
  });
  /** Held for a press like the pane sizes (`pressFocus`): pressing a chat's pane hid the bar under the pointer. */
  const inputHidden = $derived(term.pressFocus ? term.pressFocus.inputHidden : inputHiddenNow);
  // The terminal gains (or gives back) the bar's height: refit it.
  let lastInputHidden: boolean | undefined;
  $effect(() => {
    const hidden = inputHidden;
    if (lastInputHidden !== undefined && hidden !== lastInputHidden) {
      tick().then(() => { ptyRefreshToken++; });
    }
    lastInputHidden = hidden;
  });

  function toggleFullscreen(executionId: string) {
    if (fullscreenExecutionId === executionId) {
      fullscreenExecutionId = null;
    } else {
      fullscreenExecutionId = executionId;
    }
    ptyRefreshToken++;
  }

  /*
   * Live inline PTY sessions are the STORE's (desktopStore.getLiveInlinePtySession), not this
   * component's. This Terminal outlives its ExecutionBlocks — switching the foreground
   * PowerShell tab swaps `scopedExecutions` and unmounts every block of the old tab — and on
   * remount ExecutionBlock gets the recorded id back as `attachSessionId`, so InlinePtyTerminal
   * re-attaches instead of spawning a second process. An unmount never kills. Killing happens
   * where executions are REMOVED (execution-actions.removeExecutions: closing a block, retention —
   * never a clear, which takes finished output and ends nothing),
   * which is why the registry cannot live here: those paths run in the store and used to wipe
   * blocks this component had no chance to end first.
   */
  function handlePtySessionCreated(executionId: string, sessionId: string, launch?: SpawnedLaunch) {
    // InlinePtyTerminal owns the session lifecycle, so the store deliberately does
    // NOT create a DesktopProcess here. Record the desktop→session link anyway:
    // the session server outlives this page, so a reload must be able to find and
    // reattach this terminal instead of dropping it.
    desktopStore.recordInlinePtySession(executionId, sessionId, launch);
  }

  function handlePtySessionExited(executionId: string, exitCode: number | null, _sessionId?: string) {
    // Read from the store, not the terminal's own id: a `process:exited` is settled by the store
    // first (it outlives this component, and must end a block whose terminal is unmounted), and a
    // session it already forgot is not forgotten a second time.
    const live = desktopStore.getLiveInlinePtySession(executionId);
    desktopStore.completePtyExecution(executionId, exitCode);
    // The session is gone, so drop its restore record — otherwise the next reload
    // resurrects a tile for a dead process.
    if (live) desktopStore.forgetInlinePtySession(live);
    if (fullscreenExecutionId === executionId) {
      fullscreenExecutionId = null;
    }
    // The keyboard goes back to the command input through the focus owner, which the block asked
    // as it exited (center-focus handBack) — only if it still had it. Focusing here directly took
    // it from wherever the user had gone since, on any desktop.
    if (focusedPtyExecutionId === executionId) focusedPtyExecutionId = null;
  }

  return {
    get focusedPtyExecutionId() { return focusedPtyExecutionId; },
    get fullscreenExecutionId() { return fullscreenExecutionId; },
    get ptyRefreshToken() { return ptyRefreshToken; },
    get inputHiddenNow() { return inputHiddenNow; },
    get inputHidden() { return inputHidden; },
    /** The mounted terminals measure themselves again. */
    refit() { ptyRefreshToken++; },
    handlePtyFocus, handlePtyBlur, toggleFullscreen, handlePtySessionCreated, handlePtySessionExited
  };
}

export type FullScreen = ReturnType<typeof createFullScreen>;
