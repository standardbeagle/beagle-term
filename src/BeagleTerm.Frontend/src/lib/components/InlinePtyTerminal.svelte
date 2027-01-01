<script lang="ts">
  import { readonlyTerminals } from '$lib/stores/readonly-terminals.svelte';
  /**
   * InlinePtyTerminal — renders a PTY session inline within an ExecutionBlock.
   *
   * DESKTOP SWITCH: a live terminal now SURVIVES a desktop switch. Desktops
   * are CSS-hidden (App.svelte), not unmounted, and each desktop's Terminal
   * renders its OWN execution list via desktopStore.executionsForDesktop — so
   * switching desktops no longer swaps this block's keyed {#each} entry and the
   * component (and its PTY) stays mounted and alive.
   *
   * STILL DESTROYED (component unmount → recreate): switching the FOREGROUND
   * PROCESS within a desktop, or removing the execution. Across those, DOM
   * storage (dataset attributes, inline styles, component-local variables) is
   * NOT preserved — any state that must survive MUST live in the desktopStore
   * via ExecutionRenderState, never in the DOM.
   *
   * Preserved via ExecutionRenderState:
   *   - shrunkHeight: pixel height after an exited terminal shrinks to fit
   *   - screen: the terminal's serialized screen, taken at exit and at teardown. A COMPLETED
   *     block has no process to re-attach to, so its remount replays this into a read-only
   *     terminal — before, it remounted as an empty box where its output had been.
   *
   * UNMOUNT NEVER KILLS THE PROCESS. The session lives in the session server
   * (tmux model) and outlives this component; a remount for a still-running
   * session receives attachSessionId (Terminal.svelte remembers it per execution)
   * and re-attaches — the server paints the current screen — instead of
   * respawning. Killing is an explicit act (Ctrl+L clear, tab close, desktop
   * shutdown) owned by the caller, mirroring the `!sess.active` guard the agent
   * chats use. Before this, switching PowerShell tabs within a desktop unmounted
   * every inline terminal of the old tab and the cleanup killed each live one.
   */
  import { onMount, untrack } from 'svelte';
  import { openLink, linkMenu, targetFromModifiers, type LinkOrigin, type PathMenuContext } from '$lib/stores/link-open.svelte';
  import { isTouchFirst, linksOnRows, type LinkActionId, type MenuLink } from '$lib/utils/link-actions';
  import { menuLinkOf, saveToComputer } from '$lib/utils/save-local';
  import { fileTreeReveal } from '$lib/stores/file-tree-reveal.svelte';
  import { linksOnScreen } from '$lib/utils/link-scan';
  import { tryRequest } from '$lib/stores/rpc';
  import { isAbsolutePath, resolveAgentPath, type PathMatch } from '$lib/utils/agent-path-links';
  import { viewerPanels } from '$lib/stores/viewer-panels';
  import { parentDirectory } from '$lib/utils/host-path';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import { terminalFiles } from '$lib/stores/terminal-files.svelte';
  import ChatAttachmentList from './ai/ChatAttachmentList.svelte';
  import { createGpuVisibility, type GpuVisibility } from '$lib/terminal/gpu-renderer';
  import { createOutputFlow, type OutputFlow } from '$lib/terminal/output-flow';
  import { questionAnswersOf, type AnswerName } from '$lib/terminal/question-answers';
  import { writesRepaintsAtTheirSize } from '$lib/terminal/repaint-size';
  import { hasTerminalBox, onFirstBox } from '$lib/terminal/first-box';
  import { createOutputGate, type OutputGate, type OutputGateMode } from '$lib/terminal/output-gate';
  import { isUserTyping } from '$lib/terminal/input-activity';
  import { inputLatency, registerOutputGate } from '$lib/terminal/input-latency-reporter';
  import { pageVisibility } from '$lib/stores/page-visibility.svelte';
  import { ptyReattach } from '$lib/stores/pty-reattach';
  import { createPtyInstance, visibleRows, calculateDimensions, measureCellDimensions, computeShrinkHeight, type PtyInstance } from '$lib/utils/pty-setup';
  import { cellSizeKnown, noteCellSize } from '$lib/terminal/cell-pixels';
  import { computeLiveFitHeight, nextMaxCursorY, hasDrawn, cardWindow } from '$lib/utils/pty-shrink';
  import { cardCeilingPx as cardCeiling } from '$lib/utils/console-cards';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { processStore } from '$lib/stores/process.svelte';
  import { slotWaitStore } from '$lib/stores/slot-waits.svelte';
  import SlotWaitStrip from './SlotWaitStrip.svelte';
  import DrainHoldStrip from './DrainHoldStrip.svelte';
  import { remoteLinks, remoteLinkText } from '$lib/stores/remote-links.svelte';
  import UnreadTypingStrip from './UnreadTypingStrip.svelte';
  import { TYPIST, unreadTyping } from '$lib/stores/unread-typing.svelte';
  import { listenForTyping, typingQueues, type InputRefusal } from '$lib/stores/typing-queues.svelte';
  import { saidByTerminal } from '$lib/terminal/typing-queue';
  import TypingAtCursor from './TypingAtCursor.svelte';
  import { echoAheadOf } from '$lib/terminal/echo-ahead.svelte';
  import { getConnectionKind } from '$lib/utils/source';
  import { replaceFlows } from '$lib/stores/replace-flows.svelte';
  import { spawnedLaunch, type SpawnedLaunch } from '$lib/stores/launch';
  import { on } from '$lib/stores/messages';
  import { perfEnabled, perfInputSent, perfOutputReceived, perfEchoPainted } from '$lib/perf/perf';
  import { terminalTakesKey } from '$lib/utils/terminal-focus';
  import { getDesktopLifecycle } from '$lib/utils/desktop-lifecycle';
  import { classifyAttachError, classifyInputError, UNMEASURED_SPAWN, UNSEEN_START_MS } from '$lib/utils/pty-attach';
  import { loadXterm, type XtermModule } from '$lib/terminal/xterm-loader';
  import { describeLoadError } from '$lib/utils/lazy-module';
  import PaneInterruptionMarker from './PaneInterruptionMarker.svelte';
  import { secretBadges } from '$lib/stores/secret-badges.svelte';
  import type { ExecutionRenderState } from '$lib/types';
  import { bufferText, registerCopySource } from '$lib/utils/block-copy';
  import { screenRuns, textPieces, type TextPiece } from '$lib/terminal/screen-text';
  import { drawPieces, linkAt } from '$lib/terminal/screen-text-dom';
  import { themeStore } from '$lib/theme/theme.svelte';
  import { typographyStore } from '$lib/theme/typography.svelte';
  import { isInlinePtyExitWatched, publishInlinePtyExited } from '$lib/stores/inline-pty-exits';
  import { reportedExitCode, type ExitReport } from '$lib/utils/exit-status';
  import { noteExitScreen } from '$lib/stores/exit-resume-hints.svelte';
  import { centerFocus, SPAWN_SETTLE_MS, type SpawnClaim } from '$lib/stores/center-focus.svelte';
  import { desktopOf, focusIsLost } from '$lib/utils/center-focus';

  interface Props {
    command?: string;
    args?: string[];
    psSessionId?: string;
    attachSessionId?: string;
    sessionManagerId?: string;
    /** Where the process starts (an isolated task's worktree). Applies to a fresh spawn only; a reattach keeps its own. */
    cwd?: string;
    /**
     * A terminal opened beside another (a pane's Split): that terminal's daemon id. The daemon starts this one where
     * that one is NOW (`process:spawn {cwdOf}`), which `cwd` — where it was first started — is not. Fresh spawn only.
     */
    cwdOf?: string;
    /** "Start again": the daemon spawns the request it kept under this id; command/args/cwd only label it. */
    respawnOf?: string;
    /** A restart of a terminal a stop or replace cut off: its id on the daemon that went (`process:spawn {continueOf}`). */
    continueOf?: string;
    /** Attached, but a program the user's own command started (`sm:terminal`): may take the keyboard. */
    fromCommand?: boolean;
    /** When the command that started it was submitted (ms). */
    submittedAt?: number;
    /** No typed line opened it (Execution.untyped). */
    untyped?: boolean;
    executionId: string;
    /** The desktop process whose pane holds this block: its command box gets what the program never read. */
    ownerProcessId?: string | null;
    isFullscreen?: boolean;
    completed?: boolean;
    refreshToken?: number;
    /** `launch`: what the daemon says it started, on a spawn (never on an attach). */
    onSessionCreated?: (sessionId: string, launch?: SpawnedLaunch) => void;
    onSessionExited?: (sessionId: string, exitCode: number | null) => void;
    onFocus?: () => void;
    onBlur?: () => void;
    /**
     * The console's card size for this running terminal (docs/features/cli.md, Decision 2): `focus` is a window of
     * at most `focusPx` (at least 12 rows), `glance` its last 3 rows. Null: as tall as it is (the only live item,
     * or a card the user sized). A window onto the terminal, never a resize: the PTY keeps its rows.
     */
    cardSize?: { size: 'focus' | 'glance'; focusPx: number } | null;
    /** The user dragged this card's bottom edge: they chose its size, so the console stops sizing it. */
    onUserSized?: () => void;
  }

  let {
    command, args = [], psSessionId: _psSessionId, attachSessionId, sessionManagerId, cwd, cwdOf, respawnOf, continueOf,
    fromCommand = false, executionId: _executionId, ownerProcessId = null, isFullscreen = false, completed = false,
    refreshToken = 0,
    onSessionCreated, onSessionExited, onFocus, onBlur, cardSize = null, onUserSized, submittedAt, untyped = false
  }: Props = $props();

  let containerRef: HTMLDivElement;
  let wrapperRef: HTMLDivElement;
  let pty: PtyInstance | null = null;
  let processId: string | null = $state(null);
  /**
   * The session manager that answered this block's spawn, when it is not the one the block was
   * mounted with: a spawn refused by a retired manager is resent on the process's new one
   * (desktopStore.respawnAfterSessionManagerGone), and input sent through the prop's old id was
   * refused as "unknown session manager" — keystrokes went nowhere.
   */
  let answeringManager: string | undefined;

  /**
   * The session manager every request about `id` goes to: the process's binding in the store (the
   * manager whose answer last proved it alive — a re-verify rebinds it), else the one that answered
   * this block's spawn, else the prop. ONE route for attach, input, sizes, acks and paths. Input used to send
   * through the prop while attach used the binding, so after a rebind the block re-attached on the
   * new manager and then typed into the old one, which the backend no longer knew. A size sent with no
   * manager, for a program this page did not start, went to this computer's daemon: refused there, unseen.
   */
  function routeManager(id: string | null | undefined): string | undefined {
    return (id ? processStore.getProcess(id)?.sessionManagerId : undefined) ?? answeringManager ?? sessionManagerId;
  }

  /** Tells the program the size this terminal has now. */
  function tellSize() {
    if (!processId || exited) return;
    cellSizeTold = cellSizeKnown();
    processStore.resizeProcess(processId, lastCols, lastRows, routeManager(processId));
  }

  /** The program was last told its size with the size of a cell in it, which it draws pictures by. Plain: nothing renders it. */
  let cellSizeTold = false;

  /**
   * Note the size of a cell if none is known and xterm has measured one. That takes no box, so a program started unseen
   * has it too. Never over a known one: xterm's DOM renderer rounds the width to the whole row, so the same font measures
   * a hair different after a fit, and a picture that then covers another cell is left out when the terminal is painted again.
   */
  function noteMeasuredCells() {
    if (!pty || cellSizeKnown()) return;
    const cell = measureCellDimensions(pty.terminal);
    if (cell.measured) noteCellSize(cell.width, cell.height);
  }

  /**
   * The correlation ids of this block's recent writes. A refused write comes back as a
   * `process:error` echoing its id and nothing else (the backend never names the process on an
   * input refusal, see ProcessHandler.Scope), so this is how the block hears that what was typed
   * went nowhere. Bounded: only the latest writes can still be answered.
   */
  const inputCorrelations = new Set<string>();
  const INPUT_CORRELATIONS_MAX = 64;
  function sendTyped(id: string, data: string, answers?: AnswerName) {
    const manager = routeManager(id);
    unreadTyping.noteTyped({ executionId: _executionId, processId: id, ownerProcessId, sessionManagerId: manager, program: programName });
    // What the user types goes through the terminal's queue. What the terminal says by itself is never kept.
    if (!answers && !saidByTerminal(data)) {
      // All of it, also a paste from a menu and what was held for the spawn: letters are drawn early by what was typed before.
      echoAhead?.typed(data);
      return typingQueues.type(id, data);
    }
    if (typingQueues.dropsReport(id, data)) return;
    const correlationId = processStore.sendInput(id, data, manager, { typist: TYPIST, answers });
    inputCorrelations.add(correlationId);
    if (inputCorrelations.size > INPUT_CORRELATIONS_MAX) {
      const oldest = inputCorrelations.values().next().value;
      if (oldest !== undefined) inputCorrelations.delete(oldest);
    }
  }
  /** Bound to its process: the letters of a late one are drawn over this terminal. */
  let boundTerminal = $state.raw<PtyInstance['terminal'] | null>(null);
  let unbindTyping: (() => void) | null = null;
  secretBadges.ensureSubscribed();
  let exited = $state(false);
  /** The user dragged the height: theirs, also when it is taller than the pane. */
  let userSized = $state(false);

  /*
   * A finished block is shown as text, not as its canvas: the browser cannot select into a canvas, so
   * a drag across blocks could not take part of one's output (screen-text.ts). Its program is gone, so
   * the screen never changes again and the text is derived from the buffer once it is final — at
   * shrinkToContent, which a live exit and a replayed record both end with. Nothing is kept on the
   * DOM: a remount replays the record and derives it again. A picture a program drew exists only on
   * the canvas, so a block holding one keeps it; fullscreen shows the canvas too.
   */
  /** Bumped when the exited block's screen is final (shrinkToContent); 0 until then. */
  let finalScreen = $state(0);
  /** The terminal's row height, so the text's rows sit where the canvas drew them. */
  let textLineHeight = $state(0);
  const pieces: TextPiece[] | null = $derived.by(() => {
    if (!exited || finalScreen === 0 || !pty || pty.hasImages()) return null;
    return textPieces(screenRuns(pty.terminal.buffer.active, themeStore.getXtermTheme()));
  });
  const textShown = $derived(exited && !isFullscreen && pieces !== null);
  const textTheme = $derived(themeStore.getXtermTheme());

  /*
   * Until the program first draws, the block is one row of nothing — a thin outline that reads as
   * broken. Programs can legitimately take seconds to draw: opencode asks the terminal where its
   * cursor is (ESC[6n) several times and waits for each answer before it paints (~1.9s measured
   * with nobody answering), and a reattach waits on the daemon. So a block that has not drawn
   * after WAIT_SHOW_MS says what it is waiting for, animated, and the strip goes on first paint.
   * "Drawn" is text on screen or the alternate screen: opencode paints with coloured blanks.
   */
  const WAIT_SHOW_MS = 300;
  const WAIT_SLOW_MS = 4000;
  let painted = $state(false);
  let waitShown = $state(false);
  let waitSlow = $state(false);
  let waitPhase = $state<'starting' | 'attaching' | 'reattaching'>(
    untrack(() => (attachSessionId ? 'attaching' : 'starting')));
  let waitTimers: ReturnType<typeof setTimeout>[] = [];
  const programName = $derived((command ?? '').trim().split(/\s+/)[0]?.split(/[\\/]/).pop() || 'the program');
  const waitLabel = $derived(
    waitPhase === 'starting'
      ? (waitSlow ? `Waiting for ${programName} to draw…` : `Starting ${programName}…`)
      : waitPhase === 'attaching'
        ? (waitSlow ? `Still attaching to ${programName}…` : `Attaching to ${programName}…`)
        : (waitSlow ? `Still reconnecting to ${programName}…` : `Reconnecting to ${programName}…`));

  function startWaiting(phase: typeof waitPhase): void {
    for (const t of waitTimers) clearTimeout(t);
    painted = false;
    waitShown = false;
    waitSlow = false;
    waitPhase = phase;
    waitTimers = [
      setTimeout(() => { waitShown = true; }, WAIT_SHOW_MS),
      setTimeout(() => { waitSlow = true; }, WAIT_SLOW_MS),
    ];
  }

  /** After a write has been parsed: has the program put anything on screen yet? */
  function notePainted(): void {
    if (painted || !pty) return;
    if (!hasDrawn(pty.terminal.buffer.active)) return;
    painted = true;
    for (const t of waitTimers) clearTimeout(t);
    waitTimers = [];
  }

  $effect(() => {
    if (completed) return;
    untrack(() => startWaiting(waitPhase));
    return () => { for (const t of waitTimers) clearTimeout(t); waitTimers = []; };
  });

  /** Set when the backend could not spawn this process at all (see process:error). */
  let spawnFailure = $state<string | null>(null);
  /** The waiting strip is up (see WAIT_SHOW_MS). */
  const waiting = $derived(waitShown && !painted && !exited && !completed && !spawnFailure);

  /*
   * An agent program waits for an agent slot in its host's tman queue before the daemon starts it
   * (docs/features/fleet-allocation.md). The wait is the spawn's, kept by its correlation id in
   * slotWaitStore (a remounted block adopts the same id), and ends with the spawn's answer: the
   * program starting, or the user's Cancel answered `slot-cancelled`. Shown in place of the
   * "Starting…" strip, in the shared activity vocabulary, with the one thing the user can do.
   */
  let slotCorrelationId = $state<string | null>(null);
  const slotWaiting = $derived(!exited && !completed && !spawnFailure && !!slotWaitStore.get(slotCorrelationId));
  /*
   * Its host's session server is being replaced once idle (Drain → Replace → Continue): the daemon starts no new work
   * while it drains, and the backend holds this spawn until the flow moves on. Same correlation id as the slot wait.
   */
  const drainHeld = $derived(!exited && !completed && !spawnFailure && !!replaceFlows.heldFor(slotCorrelationId));
  /** A terminal on another computer: that it does not answer, was lost, or lost output. */
  const linkNews = $derived.by(() => {
    const link = remoteLinks.of(processId ?? attachSessionId);
    const text = link && remoteLinkText(link, Date.now());
    return text ? { text, link: link.link } : null;
  });
  let focused = $state(false);

  /** Letters drawn before their echo, on a Mosh host: it answers late or not at all for a while, and the terminal goes on. */
  const echoAhead = $derived(boundTerminal && getConnectionKind(routeManager(processId)) === 'mosh' ? echoAheadOf(boundTerminal) : null);
  $effect(() => {
    const echo = echoAhead;
    return () => echo?.dispose();
  });

  /**
   * `live` / `ended` for a read-only terminal (the daemon's word, readonly-terminals.svelte.ts). Its
   * cursor is drawn as a still underline that vanishes when unfocused: nothing typed here goes anywhere.
   */
  const readonlyState = $derived(readonlyTerminals.stateOf(processId));
  $effect(() => {
    if (!readonlyState || !pty) return;
    const options = pty.terminal.options;
    options.cursorBlink = false;
    options.cursorStyle = 'underline';
    options.cursorInactiveStyle = 'none';
  });
  let cellWidth = 0;
  let cellHeight = 0;
  let lastCols = 0;
  let lastRows = 0;
  let resizeObserver: ResizeObserver | null = null;
  /**
   * A live terminal holds its WebGL context only while it can be seen (gpu-renderer.ts). It watches
   * its own container, not the block: the terminal moves (dock, fullscreen) and a background desktop
   * or a parked slot has no box at all — both are "not on screen" here.
   */
  /**
   * Flow-control acks for a live stream (terminal/output-flow.ts): created when this block knows
   * its process id, ended on exit and on teardown — a terminal that goes away must tell the daemon
   * to stop counting, or a program it was holding waits out the daemon's stall limit first.
   */
  let outputFlow: OutputFlow | null = null;
  /**
   * How fast output reaches xterm, by whether anyone can see this terminal (terminal/output-gate.ts):
   * at once while it has the keyboard, coalesced while it is merely on screen, held and batched
   * (or dropped and resynced from the daemon's screen) while it is not. Keeps terminals nobody is
   * looking at off the main thread the keystroke and its echo need.
   */
  let outputGate: OutputGate | null = null;
  let releaseGate: (() => void) | null = null;
  /** The container intersects the viewport and has a box (the GPU observer's verdict). */
  let onScreen = true;
  let gpuObserver: IntersectionObserver | null = null;
  /** Re-measures the DOM renderer when the terminal gets a box back (`pty.remeasure`). */
  let boxObserver: ResizeObserver | null = null;
  let gpuVisibility: GpuVisibility | null = null;
  let resizeTimeoutId: ReturnType<typeof setTimeout> | null = null;
  /** Waiting for a first box (first-box.ts), and for the program to start without one. */
  let stopBoxWait: (() => void) | null = null;
  let unseenStartTimeoutId: ReturnType<typeof setTimeout> | null = null;
  /** Fallback kick for the first layout pass when rAF is suspended (hidden document). */
  let layoutKickTimeoutId: ReturnType<typeof setTimeout> | null = null;
  let effectRefitTimeoutId: ReturnType<typeof setTimeout> | null = null;
  let shrinkTimeoutId: ReturnType<typeof setTimeout> | null = null;
  /** The wait for output to go quiet before an exit is reported (publishExitWhenQuiet). */
  let exitPublishTimeoutId: ReturnType<typeof setTimeout> | null = null;
  /** When output last arrived, for that wait. */
  let lastOutputAt = 0;
  let destroyed = false;
  let pendingWrites = 0;
  let maxCursorY = 0;
  /**
   * The directory/title the program last reported in-band, waiting to be written to the block's
   * render state. Throttled: a busy program (Claude Code animates its title) reports many times a
   * second, and each write is a store mutation the header re-renders on.
   */
  let pendingContext: { cwd?: string; title?: string } = {};
  let contextTimeoutId: ReturnType<typeof setTimeout> | null = null;
  const CONTEXT_REPORT_MS = 500;
  /** A link printed here is this terminal's host's address: its session forwards a localhost port first. */
  function linkOrigin(): LinkOrigin {
    const source = processId ?? attachSessionId;
    return { ...(sessionManagerId ? { sessionManagerId } : {}), ...(source ? { processId: source } : {}) };
  }

  /**
   * How this block's links open — live or replayed alike. A link printed on a remote host (a dev
   * server's "Local: http://localhost:5173") is that host's address: forwarded first, then opened
   * in the user's browser. Shift / Ctrl names where it opens; a right click or the keyboard offers
   * both (link-open.svelte.ts).
   */
  // Absent outside the app shell (a mounted test); paths then stay plain text.
  const overlayManager = (() => { try { return getOverlayManager(); } catch { return undefined; } })();

  /**
   * A path printed here names a file on this terminal's host: it opens in the viewer owned by the
   * desktop process holding this terminal's session, so the viewer reads it there. A relative path
   * is resolved against the directory the program last reported (OSC 7), else its session's cwd.
   */
  /** The file a printed path names on this terminal's host: the host decides, else this window's guess. */
  async function resolvePrinted(match: PathMatch): Promise<string> {
    const smId = routeManager(processId);
    const base = desktopStore.getExecutionRenderState(_executionId)?.cwd ?? sessionManagerStore.getCwd(smId) ?? cwd;
    let target = resolveAgentPath(match.path, base);
    // A relative path is relative to the program that printed it, which may stand somewhere other
    // than the terminal started (an agent working in another repo): the host decides which file it
    // names, from where each process in the terminal is working. An older daemon, or no answer,
    // keeps this window's guess.
    if (!isAbsolutePath(match.path) && smId) {
      const outcome = await tryRequest<{ path?: string | null; exists?: boolean }>('process:resolve-path', {
        sessionManagerId: smId, processId, path: match.path, fallbackCwd: base ?? undefined
      }, { timeoutMs: 5_000 });
      if (outcome.ok && outcome.value.exists && outcome.value.path) target = outcome.value.path;
    }
    return target;
  }

  /**
   * `where`: 'panel' shows the file as a pane beside this terminal (a `viewer` process — a video plays
   * on while the user types here), 'folder' shows the folder it is in that way; else the overlay.
   */
  async function openPath(match: PathMatch, editor = false, where: 'overlay' | 'panel' | 'folder' = 'overlay') {
    const overlay = overlayManager?.activeOverlay;
    const smId = routeManager(processId);
    if (!overlay || !overlayManager) return;
    const owner = smId ? desktopStore.placeOfSession(smId) : null;
    const ownerId = owner?.shell?.processId ?? owner?.processId ?? null;
    const target = await resolvePrinted(match);
    if (!editor && where !== 'overlay') {
      const desktopId = owner?.desktopId ?? desktopStore.activeDesktopId;
      const path = where === 'folder' ? parentDirectory(target) || target : target;
      if (desktopId) viewerPanels.open(desktopId, path, { owner: ownerId, ...(owner ? { beside: owner.processId } : {}) });
      return;
    }
    if (editor) {
      overlayManager.openEditor(overlay, target, {
        ownerProcessId: ownerId,
        ...(match.line !== undefined ? { line: match.line } : {}),
        ...(match.column !== undefined ? { column: match.column } : {})
      });
    } else {
      overlayManager.openViewer(overlay, target, { ownerProcessId: ownerId });
    }
  }

  /** What this terminal can do with a path it printed (link-actions.ts), and doing it. */
  function pathMenuContext(): PathMenuContext {
    const smId = routeManager(processId);
    return {
      surface: {
        surface: 'desktop',
        canType: !readonlyState && !exited && !completed,
        hasOverlays: !!overlayManager,
        hasPanels: !!overlayManager,
        canSave: !!smId,
        hasFileTree: !!smId
      },
      perform: (action, link) => performPathAction(action, link)
    };
  }

  async function performPathAction(action: LinkActionId, link: Extract<MenuLink, { kind: 'path' }>) {
    const match: PathMatch = { path: link.path, start: 0, end: link.path.length,
      ...(link.line !== undefined ? { line: link.line } : {}), ...(link.column !== undefined ? { column: link.column } : {}) } as PathMatch;
    const smId = routeManager(processId);
    switch (action) {
      case 'open-viewer': return openPath(match);
      case 'open-viewer-panel': return openPath(match, false, 'panel');
      case 'open-folder-panel': return openPath(match, false, 'folder');
      case 'open-editor': return openPath(match, true);
      case 'copy-path':
        await navigator.clipboard?.writeText(link.path).catch(() => {});
        return;
      case 'insert-path':
        // Typed as printed: a path the scanner finds has no spaces or quotes, so it needs none.
        if (pty && !destroyed) { pty.terminal.paste(link.path + ' '); pty.terminal.focus(); }
        return;
      case 'save-local': {
        // The file the viewer would open: resolved the same way (the host first, then where this terminal stands).
        const outcome = await saveToComputer({ path: await resolvePrinted(match) }, smId);
        if (outcome) notificationStore.showToast('Saved to this computer', outcome, 'success');
        return;
      }
      case 'reveal': {
        if (!smId) return;
        const request = fileTreeReveal.reveal(smId, await resolvePrinted(match));
        // The tree shown may be another session's, which no node of answers: say so rather than nothing.
        setTimeout(() => {
          if (fileTreeReveal.current?.seq !== request.seq) return;
          fileTreeReveal.settle(request);
          notificationStore.showToast('Not in the file tree', 'The file tree shows another terminal\'s folder. Open the file tree from this terminal\'s desktop.', 'info');
        }, 4_000);
        return;
      }
    }
  }

  function linkContext() {
    return {
      // Shift+click (or a middle click) opens it as a panel beside this terminal, as for a web page.
      ...(overlayManager ? { onPath: (match: PathMatch, event: MouseEvent) => { void openPath(match, false, event?.shiftKey || event?.button === 1 ? 'panel' : 'overlay'); } } : {}),
      onLink: (uri: string, event: MouseEvent) => { void openLink(uri, linkOrigin(), targetFromModifiers(event)); },
      onLinkMenu: (uri: string, at: { x: number; y: number }) => linkMenu.show(uri, linkOrigin(), at),
      onPathMenu: (match: PathMatch, at: { x: number; y: number }) => linkMenu.showPath(menuLinkOf(match), pathMenuContext(), at),
      asker: () => processId,
      onLinksRequested: (rows: string[], at: { x: number; y: number }) => showScreenLinks(rows, at)
    };
  }

  function showScreenLinks(rows: string[], at: { x: number; y: number }, returnFocus?: HTMLElement | null) {
    const links = overlayManager ? linksOnRows(rows) : linksOnScreen(rows).map((url) => ({ kind: 'url', url }) as MenuLink);
    if (links.length > 0) linkMenu.pick(links, linkOrigin(), at, returnFocus ?? undefined, pathMenuContext());
    else notificationStore.showToast('No links on screen', 'This terminal shows no web addresses or file paths right now.', 'info');
  }

  /** The links button (touch-first displays: no hover, no right click): the screen's links, then their menu. */
  function linksButton(event: MouseEvent) {
    if (!pty) return;
    const r = (event.currentTarget as HTMLElement).getBoundingClientRect();
    showScreenLinks(visibleRows(pty.terminal, textShown), { x: r.left, y: r.bottom }, event.currentTarget as HTMLElement);
  }
  const touchFirst = isTouchFirst();

  function reportContext(update: { cwd?: string; title?: string }) {
    if (destroyed) return;
    pendingContext = { ...pendingContext, ...update };
    if (contextTimeoutId !== null) return;
    contextTimeoutId = setTimeout(() => {
      contextTimeoutId = null;
      if (destroyed) return;
      flushContext(_executionId);
    }, CONTEXT_REPORT_MS);
  }
  function flushContext(executionId: string) {
    const update = pendingContext;
    pendingContext = {};
    const current = desktopStore.getExecutionRenderState(executionId);
    const changed: { cwd?: string; title?: string } = {};
    if (update.cwd !== undefined && update.cwd !== current?.cwd) changed.cwd = update.cwd;
    if (update.title !== undefined && update.title !== current?.title) changed.title = update.title;
    if (changed.cwd !== undefined || changed.title !== undefined) {
      desktopStore.updateExecutionRenderState(executionId, changed);
    }
  }
  /** The store already holds this terminal's final screen (shrinkToContent, or a replay of it). */
  let screenSaved = false;

  // Desktop lifecycle: save terminal state before hide, restore on show.
  // The callbacks are read when FIRED, not when registered, so the effect below
  // runs once; its cleanup unsubscribes on destroy — this component remounts on
  // every foreground-process switch, and each dead registration kept its DOM
  // refs alive for the desktop's lifetime.
  const desktopLifecycle = getDesktopLifecycle();
  const onDesktopHide = () => {
    if (!pty || !wrapperRef || destroyed) return;
    if (exited) {
      const h = wrapperRef.style.height;
      if (h) desktopStore.updateExecutionRenderState(_executionId, { shrunkHeight: h });
    }
  };
  /** Fit with the cell size measured afresh, and tell the program if its size changed. */
  function refitAndTell() {
    const result = refitMeasured();
    // With no program to tell yet, the size is not noted as told: the first report of the box, once there is one, tells it.
    if (!processId || !result || (result.cols === lastCols && result.rows === lastRows)) return;
    lastCols = result.cols;
    lastRows = result.rows;
    tellSize();
  }
  const onDesktopShow = () => {
    if (!pty || !containerRef || destroyed || exited) return;
    // This runs before the browser reports the box, so before the box observer.
    takeGpuForBox();
    refitAndTell();
    pty?.terminal.refresh(0, pty.terminal.rows - 1);
  };
  $effect(() => {
    const offHide = desktopLifecycle?.onHide(onDesktopHide);
    const offShow = desktopLifecycle?.onShow(onDesktopShow);
    return () => {
      offHide?.();
      offShow?.();
    };
  });

  // Re-fit terminal when fullscreen changes or a sibling fullscreen toggle occurs.
  // Also fires on desktop switch (refreshToken increments when desktop becomes active).
  //
  // IMPORTANT: Render state that must survive desktop switches is stored in the
  // desktopStore via ExecutionRenderState, NOT in DOM attributes (dataset) or
  // component-local variables. Svelte destroys components when their desktop is
  // hidden and recreates them on switch-back -- any DOM-only state is lost.
  $effect(() => {
    isFullscreen;
    refreshToken;
    if (pty && processId && containerRef) {
      if (effectRefitTimeoutId !== null) clearTimeout(effectRefitTimeoutId);
      effectRefitTimeoutId = setTimeout(() => {
        if (destroyed) return;
        if (exited) {
          const renderState = desktopStore.getExecutionRenderState(_executionId);
          if (renderState?.shrunkHeight && wrapperRef) {
            wrapperRef.style.height = renderState.shrunkHeight;
            wrapperRef.style.minHeight = 'auto';
          }
        } else {
          refitAndTell();
          pty?.terminal.refresh(0, pty.terminal.rows - 1);
        }
      }, 50);
    }
  });

  // A new terminal font changes the size of a cell and not the box, so no observer reports it: the terminal kept its
  // columns and drew past its right edge, or short of it, until its box changed.
  $effect(() => {
    void typographyStore.current;
    untrack(() => {
      if (pty && processId && lastCols && !exited && !destroyed) refitAndTell();
    });
  });

  /**
   * Shrink the terminal wrapper to fit the actual content height after the
   * PTY process exits. This prevents exited terminals from keeping their
   * full 300px height when they only have a few lines of output.
   *
   * The computed height is stored in the desktopStore (ExecutionRenderState),
   * NOT in DOM dataset attributes. This is critical because Svelte destroys
   * and recreates components when the user switches desktops — DOM state is
   * lost, but store state survives.
   */
  function shrinkToContent() {
    if (!pty || !wrapperRef) return;
    if (!cellHeight) {
      const dims = measureCellDimensions(pty.terminal);
      cellHeight = dims.height;
    }
    const buf = pty.terminal.buffer.active;
    let { usedLines } = computeShrinkHeight(buf, cellHeight, 0, maxCursorY);
    // The alternate screen has no scrollback: made shorter than its cursor's row, it drops rows from the top for good.
    if (buf.type === 'alternate') usedLines = Math.max(usedLines, buf.cursorY + 1);
    // Behind the text the terminal is not seen, so it keeps its own rows: given all of them it drew the whole output
    // a second time, unseen. drawEveryRow gives them when it is what is looked at.
    const behindText = exited && !isFullscreen && !pty.hasImages();
    if (usedLines < pty.terminal.rows) {
      // Fewer rows hold fewer lines, and xterm would drop the oldest: the rows given up become scrollback.
      pty.terminal.options.scrollback = (pty.terminal.options.scrollback ?? 1000) + pty.terminal.rows - usedLines;
    }
    if (!behindText || usedLines < pty.terminal.rows) pty.terminal.resize(pty.terminal.cols, usedLines);
    pty.terminal.scrollToTop();
    const dims = (pty.terminal as any)?._core?._renderService?.dimensions;
    // The row's exact height: css.cell.height is the canvas' rounded one shared out, which adds up over many rows.
    const rowHeight: number = dims?.device?.cell?.height / window.devicePixelRatio || cellHeight;
    const canvasH: number = behindText ? usedLines * rowHeight : dims?.css?.canvas?.height || usedLines * cellHeight;
    const style = getComputedStyle(wrapperRef);
    const borderH = parseFloat(style.borderTopWidth) + parseFloat(style.borderBottomWidth);
    const h = `${Math.ceil(canvasH + borderH)}px`;
    wrapperRef.style.height = h;
    wrapperRef.style.minHeight = 'auto';
    // Persist to store so height AND contents survive component destroy/recreate
    // Only the rows with output: where the cursor sat higher, fitting added blank rows below, and each remount would
    // keep more of them until they pushed the output out.
    const screen = captureScreen(buf.type === 'alternate' ? undefined : Math.min(usedLines, buf.length));
    desktopStore.updateExecutionRenderState(_executionId, screen ? { shrunkHeight: h, screen } : { shrunkHeight: h });
    if (screen) screenSaved = true;
    if (exited) {
      textLineHeight = rowHeight;
      finalScreen++;
    }
  }

  /** A finished block opened to the full screen shows its terminal, with every row there is to scroll through. */
  function drawEveryRow() {
    if (!pty || destroyed) return;
    const { usedLines } = computeShrinkHeight(pty.terminal.buffer.active, cellHeight, 0, maxCursorY);
    if (usedLines > pty.terminal.rows) pty.terminal.resize(pty.terminal.cols, usedLines);
    pty.terminal.scrollToTop();
  }
  $effect(() => {
    if (exited && isFullscreen && finalScreen > 0) untrack(drawEveryRow);
  });

  /** The terminal's screen as replayable bytes (see ExecutionRenderState.screen): its first `lines` rows, or all of it. */
  function captureScreen(lines?: number): ExecutionRenderState['screen'] | undefined {
    if (!pty) return undefined;
    try {
      const marks = pty.promptMarks();
      const range = lines ? { start: 0, end: lines - 1 } : undefined;
      return {
        data: pty.serializeAddon.serialize({ range }),
        cols: pty.terminal.cols,
        ...(pty.terminal.buffer.active.type === 'alternate' ? { rows: pty.terminal.rows } : {}),
        ...(marks.length ? { marks } : {})
      };
    } catch (err) {
      console.warn('[pty] could not serialize the terminal screen', err);
      return undefined;
    }
  }

  /**
   * Draws a completed block's saved screen into a fresh, read-only terminal, then fits the block
   * to it exactly as the exit did. No process, no subscriptions: the block is a record now.
   */
  function replayScreen(xterm: XtermModule, screen: NonNullable<ExecutionRenderState['screen']>) {
    if (!containerRef) return;
    // A record never streams again: no WebGL context for it (gpu-renderer.ts). Its links still open
    // the way a live terminal's do — without them the addon's own handler called window.open, which
    // in the desktop window is a bare WebView or nothing, so a URL in a finished block was dead.
    pty = createPtyInstance(xterm, containerRef, undefined, linkContext(), false);
    pty.terminal.options.disableStdin = true;
    drawScreen(screen, shrinkToContent);
  }

  /** Writes a kept screen into the terminal; `drawn` once it is parsed. */
  function drawScreen(screen: NonNullable<ExecutionRenderState['screen']>, drawn?: () => void) {
    if (!pty) return;
    // The width it was drawn at, so nothing re-wraps; shrinkToContent sets the rows.
    if (screen.cols > 1) pty.terminal.resize(screen.cols, Math.max(pty.terminal.rows, screen.rows ?? 0));
    // What was kept is all the terminal held: its scrollback and the rows below it. This terminal can have fewer rows
    // than that one had, and would drop the oldest lines to fit, for good: the screen is kept again after the replay.
    pty.terminal.options.scrollback = (pty.terminal.options.scrollback ?? 1000) + 1000;
    pendingWrites++;
    pty.terminal.write(screen.data, () => {
      pendingWrites--;
      if (destroyed || !pty) return;
      if (screen.marks?.length) pty.restorePromptMarks(screen.marks);
      drawn?.();
    });
  }

  // ── Live fit ────────────────────────────────────────────────────────────────
  // A running block used to hold the full inline height until it exited and then snapped to its
  // content (`git pull`: a tall empty box, then a jump). While live, only the VISIBLE wrapper
  // follows the output: the container keeps its full pixel height, so the ResizeObserver never
  // fires and the PTY keeps the full row count — the program is not sent a resize for cosmetics.
  // Growth only; a full-screen (alternate-buffer) program gets the whole area at once.
  let liveFit = false;
  let liveFullHeight = 0;
  /** `.inline-pty`'s height below. */
  const STANDARD_PTY_HEIGHT = 500;

  function wrapperBorderH(): number {
    if (!wrapperRef) return 0;
    const style = getComputedStyle(wrapperRef);
    return (parseFloat(style.borderTopWidth) || 0) + (parseFloat(style.borderBottomWidth) || 0);
  }

  function beginLiveFit(containerHeight: number) {
    if (liveFit || exited || isFullscreen || !wrapperRef || !containerRef || !cellHeight) return;
    liveFit = true;
    wrapperRef.style.minHeight = '0';
    const chrome = wrapperBorderH() + aboveTerminalH();
    // In a pane shorter than the standard height the box is held to the pane by `.fits-view`, not by a height of
    // its own: a pane made taller gives the program its rows back.
    const held = parseFloat(getComputedStyle(wrapperRef).maxHeight) < STANDARD_PTY_HEIGHT;
    liveFullHeight = held ? Math.max(containerHeight, STANDARD_PTY_HEIGHT - chrome) : containerHeight;
    containerRef.style.height = `${liveFullHeight}px`;
    wrapperRef.style.height = `${computeLiveFitHeight(1, cellHeight, chrome, liveFullHeight + chrome)}px`;
  }

  /**
   * What sits in the block above the terminal — the interruption marker ("session lost", with
   * Restart and Dismiss). The live fit sized the block from terminal rows alone, so a marker
   * pushed the rows down and the block's own overflow cut off the bottom: the "Could not attach"
   * line under it showed half a row until the block was dragged larger.
   */
  function aboveTerminalH(): number {
    return containerRef?.offsetTop ?? 0;
  }

  // The marker comes and goes on its own (an interruption reported or dismissed) with no output to
  // trigger a grow, so a change to the block's children re-fits it.
  $effect(() => {
    const el = wrapperRef;
    if (!el || typeof MutationObserver === 'undefined') return;
    const observer = new MutationObserver(() => scheduleGrowLiveFit());
    observer.observe(el, { childList: true });
    return () => observer.disconnect();
  });

  // A flood calls back once per parsed chunk — hundreds a second — and growLiveFit scans the buffer
  // from the bottom and touches layout. Its answer only matters once per painted frame.
  let liveFitFrameId: number | null = null;
  function scheduleGrowLiveFit() {
    if ((!liveFit && !cardWindowOn && !cardSize) || liveFitFrameId !== null || destroyed) return;
    liveFitFrameId = requestAnimationFrame(() => {
      liveFitFrameId = null;
      if (!destroyed) growLiveFit();
    });
  }

  function watchGpuVisibility() {
    if (!pty || !containerRef || destroyed || typeof IntersectionObserver === 'undefined') return;
    gpuVisibility = createGpuVisibility(pty.gpuRenderer);
    gpuObserver = new IntersectionObserver((entries) => {
      if (destroyed || !gpuVisibility) return;
      const entry = entries[entries.length - 1];
      const r = entry.boundingClientRect;
      onScreen = entry.isIntersecting && r.width > 0 && r.height > 0;
      gpuVisibility.setVisible(onScreen);
      updateGateMode();
    }, { threshold: 0 });
    gpuObserver.observe(containerRef);

    // The IntersectionObserver above answers after the first visible frame has painted, and a DOM
    // renderer built while this terminal had no box paints that frame double-spaced. A
    // ResizeObserver answers after layout and before paint, so the spacing is right in frame one.
    if (typeof ResizeObserver === 'undefined') return;
    let hadNoBox = false;
    boxObserver = new ResizeObserver((entries) => {
      if (destroyed) return;
      const r = entries[entries.length - 1].contentRect;
      const noBox = r.width === 0 || r.height === 0;
      if (hadNoBox && !noBox) {
        takeGpuForBox();
        pty?.remeasure();
      }
      hadNoBox = noBox;
    });
    boxObserver.observe(containerRef);
  }

  /**
   * Given a box again, the terminal takes WebGL back before anything measures it: WebGL's cells are whole pixels and
   * the DOM renderer's are not, so a size measured first was corrected in a later frame. Whether it is really in view
   * (it may be scrolled out) the IntersectionObserver is asked again: it reports only a change.
   */
  function takeGpuForBox() {
    if (!gpuVisibility || !gpuObserver || !containerRef || !hasTerminalBox(containerRef)) return;
    gpuVisibility.setVisible(true);
    gpuObserver.unobserve(containerRef);
    gpuObserver.observe(containerRef);
  }

  function gateMode(): OutputGateMode {
    if (!onScreen) return 'hidden';
    if (!pageVisibility.isVisible()) return pageVisibility.onlyLocked() ? 'resting' : 'hidden';
    return focused ? 'live' : 'visible';
  }

  function updateGateMode() {
    outputGate?.setMode(gateMode());
  }

  // Focus moves the gate between live and visible.
  $effect(() => {
    void focused;
    untrack(updateGateMode);
  });

  function growLiveFit() {
    if (cardWindowOn || (cardSize && !exited)) { applyCardWindow(); return; }
    if (!liveFit || !pty || !wrapperRef || !cellHeight) return;
    const buf = pty.terminal.buffer.active;
    const { usedLines } = computeShrinkHeight(buf, cellHeight, 0, maxCursorY);
    const chrome = wrapperBorderH() + aboveTerminalH();
    const next = computeLiveFitHeight(usedLines, cellHeight, chrome, liveFullHeight + chrome, buf.type === 'alternate');
    if (next > (parseFloat(wrapperRef.style.height) || 0)) wrapperRef.style.height = `${next}px`;
  }

  /** @param keepHeight leave the wrapper at the height it shows now (a manual drag starts from it). */
  function endLiveFit(keepHeight = false) {
    if (!liveFit) return;
    liveFit = false;
    const shown = wrapperRef?.getBoundingClientRect().height ?? 0;
    if (containerRef) containerRef.style.height = '';
    if (wrapperRef) {
      wrapperRef.style.minHeight = '';
      wrapperRef.style.height = keepHeight && shown > 0 ? `${Math.round(shown)}px` : '';
    }
  }

  // ── Card window ─────────────────────────────────────────────────────────────
  // The console sizes its interactive cards (focused 60 %, others a 3-line glance). Shrinking the terminal's box
  // would resize the PTY on every focus change, so a card size is a WINDOW instead: the terminal's container is
  // pinned at the height it has (the ResizeObserver never fires, the program keeps its rows), the wrapper clips it,
  // and the container is slid up so the last drawn row and the cursor sit at the window's bottom. Leaving the card
  // size puts back exactly what was there. A transform moves the canvas and its hit-testing together, so clicks,
  // selection and links land where they are drawn.
  let cardWindowOn = false;
  let cardSaved: { wrapperH: string; wrapperMin: string; containerH: string } | null = null;
  let cardShown = $state<'focus' | 'glance' | null>(null);

  function cardCeilingPx(): number | null {
    if (!cardSize || !cellHeight || !pty) return null;
    const t = pty.terminal;
    return cardCeiling(cardSize.size, cardSize.focusPx, cellHeight, { rows: t.rows, alternate: t.buffer.active.type === 'alternate' });
  }

  function applyCardWindow() {
    if (destroyed || !wrapperRef || !containerRef || !pty) return;
    const ceiling = exited || isFullscreen ? null : cardCeilingPx();
    if (ceiling === null) { releaseCardWindow(); return; }
    if (!cardWindowOn) {
      const pinned = containerRef.getBoundingClientRect().height;
      // No box (a parked or hidden desktop): nothing to window yet; the next write or prop change tries again.
      if (pinned < 30) return;
      cardSaved = { wrapperH: wrapperRef.style.height, wrapperMin: wrapperRef.style.minHeight, containerH: containerRef.style.height };
      containerRef.style.height = `${Math.round(pinned)}px`;
      wrapperRef.style.minHeight = '0';
      cardWindowOn = true;
    }
    const buf = pty.terminal.buffer.active;
    const { usedLines } = computeShrinkHeight(buf, cellHeight, 0, maxCursorY);
    const win = cardWindow({ rows: pty.terminal.rows, usedLines, baseY: buf.baseY, cursorY: buf.cursorY }, cellHeight, ceiling);
    const chrome = wrapperBorderH() + aboveTerminalH();
    wrapperRef.style.height = `${Math.ceil(win.heightPx + chrome)}px`;
    containerRef.style.transform = win.offsetPx > 0 ? `translateY(-${win.offsetPx}px)` : '';
    cardShown = cardSize?.size ?? null;
  }

  function releaseCardWindow() {
    if (!cardWindowOn) return;
    cardWindowOn = false;
    cardShown = null;
    if (containerRef) {
      containerRef.style.transform = '';
      containerRef.style.height = cardSaved?.containerH ?? '';
    }
    if (wrapperRef) {
      wrapperRef.style.height = cardSaved?.wrapperH ?? '';
      wrapperRef.style.minHeight = cardSaved?.wrapperMin ?? '';
    }
    cardSaved = null;
    // A running block resumes following its output from where it is now.
    if (liveFit) scheduleGrowLiveFit();
  }

  $effect(() => {
    void cardSize?.size;
    void cardSize?.focusPx;
    void exited;
    void isFullscreen;
    untrack(applyCardWindow);
  });

  // Full screen is owned by the layout: let go of the inline fit.
  $effect(() => {
    if (isFullscreen) endLiveFit();
  });

  function handleContainerClick() {
    if (exited) return;
    focused = true;
    pty?.terminal.focus();
    onFocus?.();
  }

  /**
   * The focus ring follows real focus. Escape used to be the only thing that cleared it (by
   * blurring the terminal), which also kept Escape from ever reaching the program; now leaving
   * is by mouse or the reserved chord, and whichever it is, focus leaving the block clears it.
   * Nothing is refocused here — focus already went where the user sent it.
   */
  function handleFocusIn(event: FocusEvent) {
    if (exited || focused) return;
    if (!(event.target instanceof Node) || !containerRef?.contains(event.target)) return;
    focused = true;
    onFocus?.();
  }

  function handleFocusOut(event: FocusEvent) {
    const next = event.relatedTarget;
    if (next instanceof Node && wrapperRef?.contains(next)) return;
    if (!focused) return;
    focused = false;
    onBlur?.();
  }

  function fitTerminal(): { cols: number; rows: number } | null {
    if (!pty || !containerRef) return null;
    const rect = containerRef.getBoundingClientRect();
    if (rect.width < 50 || rect.height < 30) return null;
    const dims = calculateDimensions(pty.terminal, rect.width, rect.height, cellWidth, cellHeight);
    cellWidth = dims.cellWidth;
    cellHeight = dims.cellHeight;
    // A measured renderer size is the window's cell size (terminal/cell-pixels.ts): the daemon sizes
    // inline images with it. Zero (an estimate) is ignored there.
    noteCellSize(cellWidth, cellHeight);
    cellsEstimated = !dims.measured;
    pty.terminal.resize(dims.cols, dims.rows);
    return { cols: dims.cols, rows: dims.rows };
  }

  /**
   * Fit again with the cell size measured afresh. A terminal with no box (parked behind another
   * process, on a hidden desktop) cannot be measured, and it keeps the cell size it had: zeroing it
   * and failing left `cellHeight` at 0, and a running block — which starts one row tall and grows
   * with its output (live fit) — could then never grow. An idle program (agy at its prompt) showed
   * as a thin focused outline with nothing in it until it printed again. A fit that works also
   * catches the block up to what it already holds, for the same idle program.
   */
  function refitMeasured(): { cols: number; rows: number } | null {
    const prevWidth = cellWidth;
    const prevHeight = cellHeight;
    cellWidth = 0;
    cellHeight = 0;
    const result = fitTerminal();
    if (!result) {
      cellWidth = prevWidth;
      cellHeight = prevHeight;
      return null;
    }
    growLiveFit();
    return result;
  }

  /**
   * True when the last fit had to estimate the cell size (xterm had not measured its cells yet).
   * The estimate runs narrow on a HiDPI screen, so that fit has a few columns too many: a long line
   * wrapped past the pane's right edge (measured: 270 columns where 268 fit). Plain: nothing renders it.
   */
  let cellsEstimated = false;
  let estimateRefit: { dispose(): void } | null = null;

  /**
   * After a fit that estimated: fit again once xterm has drawn, when its real cell size is known,
   * and tell the PTY — so the program rewraps at the width that is actually on screen. Waits for a
   * process to tell: the size the spawn asked for is the one to correct.
   */
  function refitOnceMeasured() {
    if (!pty || estimateRefit) return;
    estimateRefit = pty.terminal.onRender(() => {
      estimateRefit?.dispose();
      estimateRefit = null;
      if (destroyed || !pty) return;
      if (!processId) { noteMeasuredCells(); refitOnceMeasured(); return; }
      const result = refitMeasured();
      if (cellsEstimated) refitOnceMeasured();
      if (!result) return;
      // The same grid is still news to a program that was never told how big a cell is.
      const sameGrid = result.cols === lastCols && result.rows === lastRows;
      if (sameGrid && (cellSizeTold || !cellSizeKnown())) return;
      lastCols = result.cols;
      lastRows = result.rows;
      tellSize();
    });
  }

  function handleResize() {
    if (!pty || !processId) return;
    const rect = containerRef?.getBoundingClientRect();
    if (!rect || rect.width < 100 || rect.height < 30) return;
    // Compute target dims WITHOUT resizing xterm yet. Resizing xterm immediately
    // (before the sanity guard, and 100ms ahead of the backend SIGWINCH) is what
    // corrupts a TUI on drag-resize: the emulator reflows to a size the PTY hasn't
    // been told about. Guard first, then apply xterm + backend TOGETHER once the
    // drag settles so the two never disagree.
    const dims = calculateDimensions(pty.terminal, rect.width, rect.height, cellWidth, cellHeight);
    cellWidth = dims.cellWidth;
    cellHeight = dims.cellHeight;
    // A measured renderer size is the window's cell size (terminal/cell-pixels.ts): the daemon sizes
    // inline images with it. Zero (an estimate) is ignored there.
    noteCellSize(cellWidth, cellHeight);
    // Reject clearly-bogus transient layout ticks; a wide monitor legitimately
    // exceeds the old 200-col ceiling, so only fence off nonsense values.
    if (dims.cols < 10 || dims.rows < 2 || dims.cols > 1000 || dims.rows > 1000) return;
    // Cleared before the comparison: a box that shrank and came back within the delay has nothing to
    // apply, and the pending size of its middle must not be.
    if (resizeTimeoutId !== null) { clearTimeout(resizeTimeoutId); resizeTimeoutId = null; }
    if (dims.cols === lastCols && dims.rows === lastRows) return;
    resizeTimeoutId = setTimeout(() => {
      resizeTimeoutId = null;
      if (!pty || !processId || destroyed) return;
      pty.terminal.resize(dims.cols, dims.rows);
      lastCols = dims.cols;
      lastRows = dims.rows;
      tellSize();
    }, 100);
  }

  /** What the files dropped here are kept under: a reattached terminal knows only the process it attaches to. */
  const filesTerminal = $derived(processId ?? attachSessionId ?? null);
  /** The way to this terminal's host, which the files on their way go on asking when this component is gone. */
  function filesManager() {
    const [id, known] = [filesTerminal, routeManager(filesTerminal)];
    return () => (id ? processStore.getProcess(id)?.sessionManagerId ?? known ?? desktopStore.sessionManagerOfSource(id) : undefined);
  }
  /*
   * A path is pasted, and a terminal attached or reset knows only from the daemon's paint that its program takes pastes: before
   * that, the path would arrive as typed keys. The first output after the last ask is that paint. A new program that draws
   * nothing gets the path when the wait for its first drawing is over.
   */
  let paintsAsked = 0;
  let modesKnown = $state(true);
  function awaitModes(): void {
    paintsAsked++;
    modesKnown = false;
  }
  const takesPaths = $derived(modesKnown && (painted || waitSlow));
  $effect(() => {
    if (!filesTerminal || !boundTerminal || !takesPaths || exited) return;
    const [id, terminal] = [filesTerminal, boundTerminal];
    return untrack(() => terminalFiles.shown(id, (text) => terminal.paste(text)));
  });

  onMount(() => {
    let unsubProcessSpawned: (() => void) | null = null;
    let unsubProcessAttached: (() => void) | null = null;
    let unsubProcessExited: (() => void) | null = null;
    let unsubProcessError: (() => void) | null = null;
    let unsubSpawnFailed: (() => void) | null = null;
    let unsubSpawnResent: (() => void) | null = null;
    let unsubProcessOutput: (() => void) | null = null;
    let unsubReattach: (() => void) | null = null;
    let unsubPageVisibility: (() => void) | null = null;
    /** The bound-but-blank resync (RESYNC_UNPAINTED_MS), cleared on teardown. */
    let unpaintedResyncId: ReturnType<typeof setTimeout> | null = null;

    /** Keys the focus owner held while this terminal was on its way (center-focus typeahead). */
    let unregisterTypeSink: (() => void) | null = null;
    /** Waiting for the terminal's first focus to move the input's typed-ahead text into it. */
    let stopTypeaheadWatch: (() => void) | null = null;
    /** This block's granted spawn claim, handed on if the block unmounts before it settled. */
    let ownClaim: SpawnClaim | null = null;
    let ownClaimAt = 0;
    /**
     * Where the claim was granted: the element and its desktop, both taken then. Teardown cannot
     * work them out — by the time it runs the block is out of the document (no desktop above it)
     * and `bind:this` may be null — so a hand-over computed there never happened and the keys this
     * block held died with it.
     */
    let ownClaimHost: HTMLElement | null = null;
    let ownClaimDesktop: string | null = null;
    /** Reads the keys held for a process not yet bound (set where the buffer lives). */
    let heldInput: () => string = () => '';

    /** Its program had ended when the block was mounted. */
    const endedBefore = completed;
    /** What is kept of such a block when it is older than the end: drawn if the daemon has no last screen. */
    let olderScreen: ExecutionRenderState['screen'];

    const teardown = () => {
      // Unmounting mid-start (the execution re-keyed, the output regrouped): the block that
      // replaces this one for the same process carries on with the claim and the held keys.
      const host = ownClaimHost;
      if (ownClaim && !exited && host && Date.now() - ownClaimAt < SPAWN_SETTLE_MS) {
        const active = document.activeElement;
        centerFocus.handOverSpawn(ownClaimDesktop, processId ?? attachSessionId ?? null, {
          claim: ownClaim,
          pending: heldInput(),
          hadFocus: !!active && host.contains(active)
        });
      }
      ownClaim = null;
      ownClaimHost = null;
      ownClaimDesktop = null;
      destroyed = true;
      estimateRefit?.dispose();
      estimateRefit = null;
      if (resizeTimeoutId !== null) clearTimeout(resizeTimeoutId);
      stopBoxWait?.();
      stopBoxWait = null;
      if (unseenStartTimeoutId !== null) clearTimeout(unseenStartTimeoutId);
      if (layoutKickTimeoutId !== null) clearTimeout(layoutKickTimeoutId);
      if (effectRefitTimeoutId !== null) clearTimeout(effectRefitTimeoutId);
      if (shrinkTimeoutId !== null) clearTimeout(shrinkTimeoutId);
      if (exitPublishTimeoutId !== null) clearTimeout(exitPublishTimeoutId);
      if (contextTimeoutId !== null) clearTimeout(contextTimeoutId);
      contextTimeoutId = null;
      if (liveFitFrameId !== null) cancelAnimationFrame(liveFitFrameId);
      liveFitFrameId = null;
      gpuObserver?.disconnect();
      gpuObserver = null;
      boxObserver?.disconnect();
      boxObserver = null;
      gpuVisibility?.dispose();
      gpuVisibility = null;
      // What the gate still holds goes into the terminal before its screen is captured below.
      outputGate?.flush();
      outputGate?.dispose();
      outputGate = null;
      releaseGate?.();
      releaseGate = null;
      unsubPageVisibility?.();
      outputFlow?.end();
      outputFlow = null;
      unregisterTypeSink?.();
      unregisterTypeSink = null;
      stopTypeaheadWatch?.();
      stopTypeaheadWatch = null;
      unsubProcessSpawned?.();
      unsubProcessAttached?.();
      unsubProcessExited?.();
      unsubProcessError?.();
      unsubSpawnFailed?.();
      unsubSpawnResent?.();
      unsubProcessOutput?.();
      unsubReattach?.();
      unbindTyping?.();
      unbindTyping = null;
      if (unpaintedResyncId !== null) clearTimeout(unpaintedResyncId);
      unpaintedResyncId = null;
      resizeObserver?.disconnect();
      // What is on screen, for a remount that finds the block completed: its process may exit
      // while nothing is mounted (the store ends the block then), and an exit whose shrink this
      // teardown just cancelled never saved it. A still-running block re-attaches instead and
      // the server repaints it, so for that one this is never read.
      //
      // Taken now (the terminal is disposed below) but WRITTEN after this batch: a teardown reads
      // `$state` as it was before the batch, so a write from here would find a block that was just
      // removed (Ctrl+L, a close) still in its process state and copy it back in — a live block
      // resurrected from nothing. A microtask runs once the flush has committed, when a removed
      // block is really gone and the write finds nothing to update.
      // A block that had ended before it was mounted and still waits for its last screen has nothing to save: what is
      // kept is better than its empty terminal.
      if (!screenSaved && (exited || !endedBefore)) {
        const taken = captureScreen();
        const screen: ExecutionRenderState['screen'] = taken && !exited ? { ...taken, midRun: true } : taken;
        const executionId = _executionId;
        if (screen) queueMicrotask(() => desktopStore.updateExecutionRenderState(executionId, { screen }));
      }
      // A directory/title reported inside the throttle window: written after the batch for the
      // same reason as the screen above.
      if (pendingContext.cwd !== undefined || pendingContext.title !== undefined) {
        const executionId = _executionId;
        queueMicrotask(() => flushContext(executionId));
      }
      // Deliberately no kill here: an unmount is a detach, never a close. See the header —
      // the process is server-owned and the next mount re-attaches to it. The kill happens
      // where the execution block is removed (execution-actions.removeExecutions), which is the
      // only act that actually ends it.
      pty?.dispose();
      pty = null;
    };

    if (completed) {
      const renderState = desktopStore.getExecutionRenderState(_executionId);
      const screen = renderState?.screen;
      // Its program ended while the block was off the screen: what is kept is older than its end, so the daemon is asked
      // for the last screen, as for a block nothing was kept of. The older one is drawn when the daemon has none.
      const outdated = !!screen?.midRun && !!attachSessionId;
      if (outdated) olderScreen = screen;
      if (!outdated && renderState?.shrunkHeight && wrapperRef) {
        wrapperRef.style.height = renderState.shrunkHeight;
        wrapperRef.style.minHeight = 'auto';
        exited = true;
      }
      // The process is gone, so there is nothing to attach to: the block's contents are the
      // screen it was left with. Replayed read-only; the store already holds it.
      if (screen && !outdated) {
        exited = true;
        screenSaved = true;
        loadXterm().then(
          (xterm) => { if (!destroyed) replayScreen(xterm, screen); },
          (cause: unknown) => { console.warn('[pty] terminal emulator failed to load', cause); }
        );
      }
      // Its program ended before the block was drawn (a quick one, a busy window): nothing was ever kept here, and the
      // daemon still has the last screen (EndedScreens). It is asked for below, by the attach any block makes.
      if (!outdated && (screen || renderState?.shrunkHeight || !attachSessionId)) return teardown;
    }
    /** The block had ended when it was mounted: it asks for its last screen, and has nothing to report. */
    const record = endedBefore;

    if (!sessionManagerId && !attachSessionId) {
      throw new Error('InlinePtyTerminal requires sessionManagerId or attachSessionId');
    }

    // The emulator is a lazily loaded chunk (see xterm-loader.ts). Everything below — the
    // terminal, the layout pass that spawns or attaches, the subscriptions — starts once it has
    // landed, in the order it always ran, so no process exists for this block before the
    // terminal that will draw it does. An unmount while it loads starts nothing.
    loadXterm().then(
      (xterm) => {
        if (!destroyed) startTerminal(xterm);
      },
      (cause: unknown) => {
        if (destroyed) return;
        console.error('[pty] terminal emulator failed to load', cause);
        spawnFailure = `Terminal failed to load: ${describeLoadError(cause)}`;
        // A spawn that never went out ends the block, as a refused spawn does. An attach does
        // not: its process is alive on the server, and the next mount retries the load.
        if (!attachSessionId) {
          exited = true;
          onSessionExited?.('', -1);
        }
      }
    );

    function startTerminal(xterm: XtermModule) {
      pty = createPtyInstance(xterm, containerRef, (event) => {
        // A focused terminal is a keyboard sink; the one chord that is still the app's is refused
        // here (terminal-focus.ts). Escape in particular is the program's — vim's normal mode,
        // Claude Code's interrupt — and must never be taken as "leave the terminal".
        // Copy/paste chords and keys xterm leaves unclaimed are handled for every terminal in
        // createPtyInstance (pty-setup.ts).
        return terminalTakesKey(event);
      }, {
        onCwd: (cwd) => reportContext({ cwd }),
        onTitle: (title) => reportContext({ title }),
        ...linkContext(),
        // A file pasted or dropped here (a screenshot, a PDF, …) goes to this terminal's host; its path is what
        // the program gets, typed as the host says to type it.
        onAttachFiles: (files, folders) => terminalFiles.attach(filesTerminal, filesManager(), files, folders),
        onFilesBesideText: (files) => terminalFiles.offer(filesTerminal, filesManager(), files),
      });
      if (record) pty.terminal.options.disableStdin = true;
      watchGpuVisibility();
      /** Names the terminal's own replies, so that with several windows open the program gets each one once. */
      const questionAnswers = questionAnswersOf(pty.terminal);
      const writeRepaint = writesRepaintsAtTheirSize(pty.terminal);
      outputGate = createOutputGate({
        write: (chunks) => { for (const c of chunks) writeOutputData(c.data, c.seq); },
        // Dropped unparsed: acknowledged at once, so the daemon never stalls a hidden program.
        discard: (bytes) => flowFor(processId)?.parsed(bytes),
        resync: () => { if (processId) resyncFromScreen(processId, 'gap'); },
        isTyping: () => isUserTyping()
      });
      releaseGate = registerOutputGate(outputGate);
      unsubPageVisibility = pageVisibility.subscribe(() => updateGateMode());
      updateGateMode();

      /** Every chunk of this terminal's output enters here, and the gate decides when xterm sees it. */
      function receiveOutput(data: Uint8Array, seq?: number) {
        if (outputGate) outputGate.push(data, seq);
        else writeOutputData(data, seq);
      }

      let spawnCorrelationId: string | null = null;
      /** The spawn in flight was adopted from the store, not sent at this terminal's measured size. */
      let spawnAdopted = false;
      /** This block's own `process:attach`, so its refusal is told apart from another window's. */
      let attachCorrelationId: string | null = null;
      /** This block starts a tile's command. Read now: the store may have dropped the block by the time the answer is here. */
      const startsTile = !!desktopStore.tileStartOf(_executionId);
      /** The correlation id of a soft reattach still unanswered: its refusal is ignored (pty-reattach.ts). */
      let softAttachCorrelationId: string | null = null;
      let ourSessionCreated = false;
      /**
       * Keys typed into the terminal before its process is bound — the spawn is still in flight,
       * which on a WSL or SSH host is a round trip or more. They used to be dropped (onData had no
       * process to send them to), so the first characters typed into a fresh `vim` vanished.
       * Held here, all of it, and sent, in order, the moment it binds.
       */
      let pendingInput = '';
      heldInput = () => (processId ? '' : pendingInput);

      function handleSessionReady() {
        followBox();
        if (processId && !exited) {
          const id = processId;
          listenForTyping();
          unbindTyping?.();
          unbindTyping = typingQueues.bind(id, { program: programName, manager: () => routeManager(id), refused: inputRefused });
          boundTerminal = pty?.terminal ?? null;
          const held = pendingInput;
          pendingInput = '';
          if (held) sendTyped(processId, held);
        }
      }

      /** The program never started: say that what was held for it went nowhere. */
      function noteNeverSent() {
        if (!pendingInput) return;
        pendingInput = '';
        unreadTyping.neverSent({ executionId: _executionId, ownerProcessId, program: programName });
      }

      /** This stream's flow-control acks, made on first use once the process id is known. */
      function flowFor(id: string | null): OutputFlow | null {
        if (!id || exited || destroyed) return null;
        if (!outputFlow) {
          outputFlow = createOutputFlow(
            (bytes) => processStore.ackOutput(id, { bytes }, routeManager(id)),
            () => processStore.ackOutput(id, { stop: true }, routeManager(id))
          );
        }
        return outputFlow;
      }

      /**
       * The normal screen's text, scrollback included, trailing blanks dropped. A row the terminal
       * wrapped is joined to the one before it without a break: a long line wraps wherever the
       * pane's width puts it, and a break there split words and ids (a session id cut in two at
       * the edge of a narrow pane was not found).
       */
      function readScreen(): string {
        const buffer = pty?.terminal.buffer.normal;
        if (!buffer) return '';
        const lines: string[] = [];
        for (let i = 0; i < buffer.length; i++) {
          const line = buffer.getLine(i);
          const text = line?.translateToString(true) ?? '';
          if (line?.isWrapped && lines.length > 0) lines[lines.length - 1] += text;
          else lines.push(text);
        }
        return lines.join('\n').trimEnd();
      }

      /**
       * Hands the final screen to whoever waits on this block, once output has been quiet for a
       * moment. The exit and the last output travel on nothing that orders them (output is flow
       * controlled, the exit is not), so the screen at the instant of the exit can lack the very
       * line that says why — a refusal printed as the program quit. Bounded: a stream that never
       * goes quiet is published as it stands.
       */
      const EXIT_QUIET_MS = 250;
      const EXIT_SETTLE_MAX_MS = 3000;
      function publishExitWhenQuiet(exitCode: number | null, since = Date.now()) {
        if (destroyed) return;
        const quiet = pendingWrites === 0 && Date.now() - lastOutputAt >= EXIT_QUIET_MS;
        if (quiet || Date.now() - since >= EXIT_SETTLE_MAX_MS) {
          const screen = readScreen();
          // Its own resume line (`claude … --resume <id>`), for the ended tile's Resume.
          noteExitScreen(_executionId, screen);
          if (isInlinePtyExitWatched(_executionId)) publishInlinePtyExited(_executionId, { exitCode, screen });
          return;
        }
        exitPublishTimeoutId = setTimeout(() => publishExitWhenQuiet(exitCode, since), 50);
      }

      function handleExit(exitCode: number | null) {
        // The program is gone: if it had the keyboard, the command input of its pane takes it back.
        if (containerRef && !exited) centerFocus.handBack(containerRef);
        // What the gate holds is the program's last words: written before the flow ends. A hidden
        // terminal that overflowed has no screen left to resync from, so it says what it skipped.
        if (outputGate?.end()) writeNotice('\x1b[90m[output while hidden was skipped]\x1b[0m');
        exited = true;
        if (processId) typingQueues.ended(processId);
        if (filesTerminal) terminalFiles.ended(filesTerminal);
        // The program is gone: no reader left to free, and nothing more streams in.
        outputFlow?.end(false);
        outputFlow = null;
        focused = false;
        // A card window first (it restores what the live fit had), then the live fit's pixel lock: shrinkToContent
        // sets the final height itself.
        releaseCardWindow();
        endLiveFit(true);
        resizeObserver?.disconnect();
        resizeObserver = null;
        let leftAlternate = false;
        function waitAndShrink() {
          if (destroyed) return;
          if (pendingWrites > 0) {
            shrinkTimeoutId = setTimeout(waitAndShrink, 50);
          } else if (!leftAlternate && pty?.terminal.buffer.active.type === 'alternate') {
            // The program is gone but its full-screen frame is still up (killed, or it exited
            // without leaving the alternate screen). Nothing else will leave it, and measuring it
            // keeps the block at full height — leave it, then shrink to what the normal screen holds.
            leftAlternate = true;
            pendingWrites++;
            pty.terminal.write('\x1b[?1049l', () => { pendingWrites--; });
            shrinkTimeoutId = setTimeout(waitAndShrink, 0);
          } else {
            // Nothing streams into it any more: hand its WebGL context back for good (gpu-renderer.ts).
            gpuObserver?.disconnect();
            gpuObserver = null;
            if (gpuVisibility) gpuVisibility.retire();
            else pty?.gpuRenderer.release();
            shrinkToContent();
            shrinkTimeoutId = null;
            // Output has drained and the normal screen is back: what it says is final, once
            // nothing more is arriving.
            publishExitWhenQuiet(exitCode);
          }
        }
        shrinkTimeoutId = setTimeout(waitAndShrink, 50);
        const sid = processId ?? '';
        if (!record) onSessionExited?.(sid, exitCode);
      }

      /**
       * A reconnect cut this terminal's stream: the daemon released it when the old link died and
       * delivers nothing until it is attached again (pty-reattach.ts). The attach paints the current
       * screen as if onto a fresh terminal, so the terminal is reset first — through the write
       * queue, so it lands after whatever old output is still being parsed and before the paint.
       */
      /**
       * A line of our own on a block that stays live (typed-ahead input it could not keep, output skipped while hidden).
       * It goes through the parse queue like output and grows the live fit the same way: written
       * bare, it landed below a block one row tall and showed cut off until the block was dragged
       * larger.
       */
      function writeNotice(line: string) {
        if (!pty) return;
        pendingWrites++;
        pty.terminal.writeln(line, () => {
          pendingWrites--;
          if (pty) maxCursorY = nextMaxCursorY(maxCursorY, pty.terminal.buffer.active);
          notePainted();
          scheduleGrowLiveFit();
        });
      }

      /**
       * Makes this terminal show what the daemon's screen shows, whatever it missed. The ONE remedy
       * for every way the stream reaching this block can diverge from the process — a reconnect
       * that cut it (pty-reattach.ts), bytes this window lost before it subscribed (onOutput's
       * onGap), a block that is bound and still blank when the program should have drawn
       * (RESYNC_UNPAINTED_MS). The daemon holds the screen (PtyScreen), so the cure never depends
       * on having seen byte zero: an attach by the holder paints the current screen. The terminal
       * is reset first — through the write queue, so it lands after whatever old output is still
       * being parsed and before the paint, which assumes a fresh terminal.
       *
       * A reconnect puts the waiting strip back up (the user should see it) and makes the process
       * the foreground one, as any attach does; a gap or a blank block resyncs quietly and leaves
       * both alone.
       */
      function resyncFromScreen(id: string, reason: 'reattach' | 'gap' | 'unpainted', soft = false) {
        if (destroyed || exited || !pty || processId !== id) return;
        clearUnpaintedResync();
        // Whatever the gate still holds predates the reset below; the paint replaces it.
        outputGate?.reset();
        // The daemon starts a new flow-control window with every claim; the next output opens a
        // new one here too (flowFor), acked from zero.
        outputFlow?.end(false);
        outputFlow = null;
        maxCursorY = 0;
        if (reason === 'reattach') startWaiting('reattaching');
        pendingWrites++;
        pty.terminal.write('\x1bc', () => { pendingWrites--; });
        awaitModes();
        attachCorrelationId = reason === 'reattach'
          ? processStore.attachProcess(id, routeManager(id), lastCols, lastRows)
          : processStore.resyncProcess(id, lastCols, lastRows, routeManager(id));
        if (reason === 'reattach') typingQueues.reattached(id);
        softAttachCorrelationId = soft ? attachCorrelationId : null;
      }

      /**
       * How long a freshly bound block may stay blank before it asks the daemon for its screen.
       * Under WAIT_SLOW_MS, so a block that lost its first burst has healed before it says it is
       * still waiting. Once per bind: a program that genuinely has not drawn (a slow starter, a
       * `sleep` on a PTY) costs one attach that paints a blank screen, never a loop.
       */
      const RESYNC_UNPAINTED_MS = 2500;
      function clearUnpaintedResync() {
        if (unpaintedResyncId !== null) clearTimeout(unpaintedResyncId);
        unpaintedResyncId = null;
      }
      function armUnpaintedResync(id: string) {
        clearUnpaintedResync();
        if (destroyed) return;
        unpaintedResyncId = setTimeout(() => {
          unpaintedResyncId = null;
          if (painted) return;
          // Hidden output is held by the gate, not lost: ask again once it could have been written.
          if (outputGate?.mode === 'hidden') { armUnpaintedResync(id); return; }
          resyncFromScreen(id, 'unpainted');
        }, RESYNC_UNPAINTED_MS);
      }

      function listenForReattach(id: string) {
        unsubReattach?.();
        unsubReattach = ptyReattach.on(id, (o) => resyncFromScreen(id, 'reattach', o.soft));
      }

      function writeOutputData(data: Uint8Array, seq?: number) {
        if (!pty) return;
        // Two distinct latencies: "echo" is bytes-arrived (what the backend can also see the
        // tail of), "paint" is xterm's write callback — the first moment the character is
        // actually on screen. The gap between them is frontend render cost.
        const arrivedAt = perfEnabled() ? performance.now() : 0;
        lastOutputAt = Date.now();
        const sid = processId ?? '';
        perfOutputReceived(sid);
        pendingWrites++;
        const flow = flowFor(processId);
        questionAnswers?.written(seq);
        const asked = paintsAsked;
        const parsed = () => {
          if (asked === paintsAsked) modesKnown = true;
          questionAnswers?.parsed();
          pendingWrites--;
          flow?.parsed(data.length);
          inputLatency.outputParsed(sid);
          if (perfEnabled()) perfEchoPainted(sid, arrivedAt);
          // A dock can take the terminal away while this was being written.
          if (!pty) return;
          maxCursorY = nextMaxCursorY(maxCursorY, pty.terminal.buffer.active);
          notePainted();
          scheduleGrowLiveFit();
        };
        // Output the program wrote has a number; a repaint has none (PtyOutputPump).
        if (seq === undefined) writeRepaint(data, parsed);
        else pty.terminal.write(data, parsed);
      }

      /** When the first layout was asked for: how long this terminal has been without a box. */
      const layoutAskedAt = Date.now();

      async function sizeAndCreate() {
        // Awaited only while a font loads: a box is reported before its first paint, and the size belongs in that frame.
        if (document.fonts?.status === 'loading') {
          try { await document.fonts.ready; } catch {}
        }
        if (!pty || !containerRef || destroyed || exited) return;
        if (!hasTerminalBox(containerRef)) {
          waitForBox();
          return;
        }
        cellWidth = 0;
        cellHeight = 0;
        const result = fitTerminal();
        if (!result) return;
        if (unseenStartTimeoutId !== null) clearTimeout(unseenStartTimeoutId);
        unseenStartTimeoutId = null;
        const { height } = containerRef.getBoundingClientRect();
        lastCols = result.cols;
        lastRows = result.rows;
        if (cellsEstimated) refitOnceMeasured();
        beginLiveFit(height);

        if (ourSessionCreated || spawnCorrelationId) {
          // Started unseen: the program learns its real size now, or once its spawn is answered (spawnAdopted).
          growLiveFit();
          tellSize();
        } else if (attachSessionId) {
          processId = attachSessionId;
          ourSessionCreated = true;
          // Subscribe to output BEFORE attaching: the server replays its buffered scrollback as
          // part of the attach, so the listener must be registered first or the replay is dropped
          // (the attach path previously never subscribed — attaching showed nothing).
          // No onGap: the attach below paints the daemon's screen, which covers any gap.
          unsubProcessOutput = processStore.onOutput(attachSessionId, receiveOutput);
          // attach, NOT foreground. Only process.attach rebinds the server-side
          // ManagedProcess._attachedClient to this connection; foreground merely flips state and
          // drains into whatever client is bound — which, after an app restart, is nothing at all.
          // Using foreground here is why a restored /claude or htop came back with the right label
          // and a permanently empty terminal. See processStore.attachProcess.
          // Under the manager the process is bound to NOW (processStore, rebound by every re-verify),
          // not the one this block was created with: after the link to the backend comes back that
          // id is one the new backend never registered, and an attach under it was asked of the
          // local daemon — whose "not found" for a remote terminal is true of itself only.
          awaitModes();
          // An ended one is only read: it does not take the foreground from a terminal that runs.
          attachCorrelationId = record
            ? processStore.resyncProcess(attachSessionId, lastCols, lastRows, routeManager(attachSessionId))
            : processStore.attachProcess(attachSessionId, routeManager(attachSessionId), lastCols, lastRows);
          listenForReattach(attachSessionId);
          if (!record) onSessionCreated?.(attachSessionId);
          handleSessionReady();
        } else {
          startProgram();
        }
      }

      /**
       * A pane drawn as a strip or as text, a docked tile, a desktop nobody looks at: no box may ever come. The browser
       * says when one does, and the program is asked for all the same (it used to start only when the user went there).
       */
      function waitForBox() {
        if (destroyed || exited || stopBoxWait || !containerRef) return;
        stopBoxWait = onFirstBox(containerRef, () => {
          stopBoxWait = null;
          if (!exited) void sizeAndCreate();
        });
        if (unseenStartTimeoutId !== null) return;
        unseenStartTimeoutId = setTimeout(() => {
          if (!destroyed && !exited && !attachSessionId && !spawnCorrelationId) startUnseen();
        }, Math.max(0, layoutAskedAt + UNSEEN_START_MS - Date.now()));
      }

      /** Ask for the program at `lastCols` x `lastRows`. */
      function startProgram() {
        // The store ended this block while it waited for a box (its spawn was refused or cancelled): it stays ended.
        if (completed) return;
        // A spawn already in flight for this block means this component is the REPLACEMENT for
        // one that asked for it and was unmounted before the reply came back (a foreground
        // switch, a refresh — the window is spawn-latency wide). Adopt its correlation id
        // instead of spawning again: a second process would leave the first running unseen,
        // with nothing holding its id to kill it. The store outlives the component and carries
        // the binding either way (see desktopStore.registerInlineSpawn).
        const adopted = desktopStore.getPendingInlineSpawn(_executionId);
        if (adopted) {
          spawnCorrelationId = adopted;
          slotCorrelationId = adopted;
          // Its size was asked by someone else (a remount's predecessor, or the store's spawn of a restart sent
          // before this terminal had a box): the PTY is told this terminal's measured size once it binds.
          spawnAdopted = true;
          return;
        }
        // Before it starts: timg asks for the size of a cell once, at once.
        noteMeasuredCells();
        cellSizeTold = cellSizeKnown();
        spawnCorrelationId = processStore.spawnProcess(sessionManagerId!, command ?? '', lastCols, lastRows, args, true, cwd, respawnOf,
          desktopStore.inlineSpawnPlacement(_executionId), continueOf, undefined, cwdOf, undefined,
          desktopStore.tileStartOf(_executionId));
        slotCorrelationId = spawnCorrelationId;
        // With what was asked for, so the store can send it again if the daemon answers that it
        // no longer knows the session manager (see desktopStore.respawnAfterSessionManagerGone).
        desktopStore.registerInlineSpawn(_executionId, spawnCorrelationId,
          { command: command ?? '', args, cols: lastCols, rows: lastRows, cwd, ...(respawnOf ? { respawnOf } : {}),
            ...(continueOf ? { continueOf } : {}), ...(cwdOf ? { cwdOf } : {}) });
      }

      /** The size of a program whose terminal has no box yet (UNMEASURED_SPAWN). */
      function sizeUnseen() {
        lastCols = UNMEASURED_SPAWN.cols;
        lastRows = UNMEASURED_SPAWN.rows;
        // The emulator is the size the program draws for, so what it draws before it is seen is not wrapped wrong.
        pty?.terminal.resize(lastCols, lastRows);
      }

      /** Start the program of a terminal that has no box. */
      function startUnseen() {
        sizeUnseen();
        spawnAdopted = true;
        startProgram();
      }

      // Kick off the first layout pass on the next frame when we can, but never
      // *depend* on a frame arriving: requestAnimationFrame is suspended while the
      // document is hidden (minimised window, background tab, an off-screen host
      // window). Gating session spawn on rAF alone meant a PTY launched while the
      // window was hidden never spawned at all — no process, no output, no error,
      // just an empty terminal pane that stayed blank until the tab was shown.
      // Whichever of the two fires first wins; startLayout is idempotent.
      let layoutStarted = false;
      function startLayout() {
        if (layoutStarted || destroyed) return;
        layoutStarted = true;
        void sizeAndCreate();
      }
      requestAnimationFrame(startLayout);
      layoutKickTimeoutId = setTimeout(startLayout, 100);

      /** From the moment the program is known: the first report is the box as it is, so nothing before it is missed. */
      function followBox() {
        if (destroyed || resizeObserver || !containerRef || !processId) return;
        resizeObserver = new ResizeObserver(() => handleResize());
        resizeObserver.observe(containerRef);
      }

      // An attach sets the size it was sent with. The backend may still have been reaching the host when a later size was
      // sent, and that one is then dropped, or handled first and undone. The answer says which size the program has.
      unsubProcessAttached = on<{ processId?: string; cols?: number; rows?: number }>('process:attached', (payload) => {
        if (!processId || payload.processId !== processId || !payload.cols || !payload.rows) return;
        if (payload.cols !== lastCols || payload.rows !== lastRows) tellSize();
      });

      unsubProcessSpawned = on<{ correlationId: string; processId: string; pid: number; sessionManagerId: string; command?: string; args?: string[]; cwd?: string;
        existing?: boolean; ended?: { exitCode?: number | null; lostWith?: string | null } }>('process:spawned', (payload) => {
        if (ourSessionCreated) return;
        if (payload.correlationId !== spawnCorrelationId) return;
        // It ran on a server that stopped: the store brings the tile back in this block's place.
        if (startsTile && payload.ended?.lostWith) return;

        processId = payload.processId;
        if (payload.sessionManagerId) answeringManager = payload.sessionManagerId;
        ourSessionCreated = true;
        handleSessionReady();
        const cellsAreNews = !cellSizeTold && cellSizeKnown();
        if ((spawnAdopted || cellsAreNews) && !payload.existing && lastCols > 0 && lastRows > 0) tellSize();

        const boundId = payload.processId;
        unsubProcessOutput = processStore.onOutput(boundId, receiveOutput, () => resyncFromScreen(boundId, 'gap'));
        listenForReattach(boundId);
        armUnpaintedResync(boundId);

        onSessionCreated?.(payload.processId, spawnedLaunch(payload));

        // Its exit outran this reply (a program that quits at once): `process:exited` named an
        // id this block did not have yet, so it is claimed here or the block runs forever.
        const early = processStore.takeEarlyExit(payload.processId) ?? payload.ended;
        if (early) {
          if (!exited) handleExit(early.exitCode ?? null);
          unreadTyping.ended(payload.processId, true);
        } else if (payload.existing) {
          // Another window started it (the daemon starts a tile's command once): this one attaches, which paints its screen.
          awaitModes();
          attachCorrelationId = processStore.attachProcess(boundId, routeManager(boundId), lastCols, lastRows);
        }
      });

      unsubProcessExited = on<{ processId: string } & ExitReport>('process:exited', (payload) => {
        // Once: a window that comes back after the end is told again, with the last screen (EndedScreens in the daemon).
        if (payload.processId === processId && pty && !exited) {
          handleExit(reportedExitCode(payload));
        }
      });

      /** What a refused input says about the program. The keys themselves are the queue's (typing-queues.svelte.ts). */
      function inputRefused(payload: InputRefusal) {
        const target = processId ?? attachSessionId;
        if (!target || exited) return;
        const verdict = classifyInputError(payload);
        if (verdict === 'gone') {
          pty?.terminal.writeln(`\x1b[90m[process no longer running]\x1b[0m`);
          handleExit(-1);
          unreadTyping.ended(target, false);
        } else if (verdict === 'ended') {
          unreadTyping.ended(target, false);
        } else if (verdict === 'restarted') {
          unreadTyping.ended(target, true);
          desktopStore.reportProcessesLostWithDaemon([target]);
        } else if (verdict === 'undelivered') {
          desktopStore.reportInlineAttachFailure(_executionId, target, `Input was not delivered: ${payload.error}`);
        }
      }

      // Spawn failure. Without this the terminal waits forever for a process:spawned
      // that never arrives, leaving an empty PTY pane with no exit code and no
      // explanation — the same blank block for an unknown command, an unregistered
      // session, and an unreachable bridge alike. Match on correlationId so only the
      // component that requested this spawn reacts to it.
      unsubProcessError = on<{ error: string; correlationId?: string; code?: string; processId?: string }>('process:error', (payload) => {
        // A refusal of something typed here. Never silent: a pane that takes focus and drops every
        // key reads as a hung program. What it means is decided once (classifyInputError).
        if (payload.correlationId && inputCorrelations.delete(payload.correlationId)) return inputRefused(payload);
        // An attach's refusal. It used to be ignored (this handler only knew spawns), so a block
        // re-attaching to a process that died while it was unmounted sat live and empty for good.
        // A spawned block attaches too once a reconnect re-attaches it (listenForReattach).
        const attachTarget = attachSessionId ?? (attachCorrelationId ? processId : null);
        // A soft reattach (pty-reattach.ts) was asked before restore had a verdict: its refusal proves nothing here,
        // and restore's verdict — alive, exited, or lost with its daemon — is what the block shows.
        if (softAttachCorrelationId && payload.correlationId === softAttachCorrelationId) {
          softAttachCorrelationId = null;
          return;
        }
        if (attachTarget && !exited) {
          const verdict = classifyAttachError(payload, { processId: attachTarget, correlationId: attachCorrelationId });
          if (record) {
            // Its last screen is not kept any more, or cannot be had: the block shows the older one, or stays the empty
            // record it was.
            if (verdict === 'ignore') return;
            if (olderScreen) drawScreen(olderScreen);
            handleExit(null);
            return;
          }
          if (verdict === 'restarted') {
            // Its daemon was replaced (the backend retired the manager it ran under): a casualty,
            // not an exit — a tombstone with Restart, and the record kept.
            typingQueues.ended(attachTarget);
            unreadTyping.ended(attachTarget, true);
            desktopStore.reportProcessesLostWithDaemon([attachTarget]);
          } else if (verdict === 'gone') {
            // The owning host says the process does not exist: end the block, and (through
            // onSessionExited) forget its restore record.
            pty?.terminal.writeln(`\x1b[90m[process no longer running]\x1b[0m`);
            handleExit(-1);
            unreadTyping.ended(attachTarget, false);
          } else if (verdict === 'failed') {
            // Not proven gone: an `unverified` interruption, never a raw error line. The block keeps
            // its screen and record; it is retried quietly, then its pane marker (below) offers
            // Retry and Dismiss and the owner's dock card shows it (inline-attach-failure.ts).
            desktopStore.reportInlineAttachFailure(_executionId, attachTarget, payload.error);
          }
          return;
        }
        if (ourSessionCreated || !spawnCorrelationId) return;
        if (payload.correlationId !== spawnCorrelationId) return;
        // The daemon no longer knows the session manager (it restarted). The store owns that
        // refusal: it rebinds and resends (onInlineSpawnResent below), or ends the block with the
        // error (onInlineSpawnFailed). Acting here too would race it.
        // So is a wait for an agent slot the user cancelled (`slot-cancelled`): the store ends the
        // block with a plain note, since nothing started, and tells this terminal to stop waiting.
        // And a question about the other computer (`remote-compile`): the block ends with it and a button.
        if (payload.code === 'session-manager-gone' || payload.code === 'slot-cancelled' || payload.code === 'remote-compile') return;
        spawnFailure = payload.error;
        pty?.terminal.writeln(`\x1b[31m${payload.error}\x1b[0m`);
        noteNeverSent();
        handleExit(-1);
      });

      // The store ended this block's spawn — the link dropped, or the backend went silent past the
      // spawn's deadline. The error is on the block already; stop waiting and close the pane.
      // The request may be one this terminal has not adopted yet (it still waits for a box).
      unsubSpawnFailed = desktopStore.onInlineSpawnFailed(_executionId, () => {
        if (ourSessionCreated || exited) return;
        spawnCorrelationId = null;
        slotCorrelationId = null;
        noteNeverSent();
        handleExit(-1);
      });

      // The store sent this block's spawn again after rebinding its process: the reply that binds
      // the terminal now carries the new correlation id.
      unsubSpawnResent = desktopStore.onInlineSpawnResent(_executionId, (correlationId) => {
        if (ourSessionCreated || exited) return;
        spawnCorrelationId = correlationId;
        slotCorrelationId = correlationId;
        // Sent again as it was asked for first, which can be before this terminal was measured.
        if (!lastCols) sizeUnseen();
        spawnAdopted = true;
      });

      pty.terminal.onData((data: string) => {
        const answers = questionAnswers?.nameOf(data);
        if (exited) return;
        // The block is up before its process is: hold what is typed until the spawn names it,
        // rather than dropping it (a command typed straight after `/x bash` never ran).
        if (!processId) {
          pendingInput += data;
          return;
        }
        // A read-only terminal (fed by a client, docs/features/readonly-terminals.md) sends nothing
        // anywhere — not keys, not xterm's own replies to queries in the feed. A key the user typed
        // raises one brief hint on the block instead of vanishing silently.
        if (readonlyTerminals.swallowInput(processId, focused && isUserTyping())) return;
        // Stamp before the send so "fe.pty.echo" covers the whole round trip the user
        // feels: serialize → socket → backend → transport → shell → echo back → paint.
        perfInputSent(processId);
        // onData also carries xterm's own replies to terminal queries (DA, CPR), which a hidden
        // terminal's batch can provoke: only input from a focused terminal under a key counts.
        if (focused && isUserTyping()) inputLatency.inputSent(processId);
        sendTyped(processId, data, answers);
      });

      // Typed-ahead keys the focus owner held for this terminal go to its program.
      if (containerRef) {
        unregisterTypeSink = centerFocus.registerTypeSink(containerRef, (data, paste) => {
          if (exited) return;
          if (paste) pty?.terminal.paste(data);
          else pty?.terminal.input(data, true);
        });
      }

      // A terminal the user just started takes the keyboard — through the focus owner, which
      // refuses when the user has moved on since submitting, the desktop is not on screen, or the
      // block is only re-attaching (a restore, a tmux pane, a reconnect). It used to focus itself
      // unconditionally on every fresh spawn, up to 30s after the submit if the route waited.
      // A block for this same process that unmounted while starting (re-keyed, regrouped) hands
      // its claim and held keys to this one.
      const adopted = containerRef && !record ? centerFocus.adoptSpawn(desktopOf(containerRef), attachSessionId ?? null, containerRef) : null;
      if (adopted && containerRef) {
        // Typed in the block before this one, so before anything typed here.
        if (adopted.pending) pendingInput = adopted.pending + pendingInput;
        ownClaim = adopted.claim;
        ownClaimAt = Date.now();
        ownClaimHost = containerRef;
        ownClaimDesktop = desktopOf(containerRef);
        if (adopted.hadFocus || focusIsLost(document.activeElement)) {
          focused = true;
          pty.terminal.focus();
          onFocus?.();
        }
        watchFirstFocus(adopted.claim);
      } else if ((!attachSessionId || fromCommand) && containerRef && !record) {
        // A terminal the user just started takes the keyboard — through the focus owner, which
        // refuses when the user has moved on since submitting, the desktop is not on screen, or the
        // block is only re-attaching (a restore, a tmux pane, a reconnect). It used to focus itself
        // unconditionally on every fresh spawn, up to 30s after the submit if the route waited.
        const claim = centerFocus.claimSpawn(containerRef, { spawned: !attachSessionId, key: attachSessionId, submittedAt, untyped });
        if (claim.granted) {
          ownClaim = claim;
          ownClaimAt = Date.now();
          ownClaimHost = containerRef;
          ownClaimDesktop = desktopOf(containerRef);
          focused = true;
          // What the user typed into the command input after submitting was meant for this program.
          // Before the focus: that puts in what was held after it (center-focus landHeld).
          if (claim.typeahead) pty.terminal.input(claim.typeahead, true);
          pty.terminal.focus();
          onFocus?.();
          watchFirstFocus(claim);
        }
      } else if (containerRef && !record) {
        centerFocus.noteAttached(containerRef);
      }

      /**
       * The xterm may not take focus yet (the block mounts before it is laid out); keys typed until
       * it does still land in the input. Move them when the terminal gets the keyboard.
       */
      function watchFirstFocus(claim: SpawnClaim) {
        const host = containerRef;
        if (!host) return;
        const take = () => {
          const more = claim.takeTypeahead();
          if (more && !exited) pty?.terminal.input(more, true);
        };
        if (host.contains(document.activeElement)) {
          take();
          return;
        }
        const onFirstFocus = () => {
          host.removeEventListener('focusin', onFirstFocus);
          stopTypeaheadWatch = null;
          take();
        };
        host.addEventListener('focusin', onFirstFocus);
        stopTypeaheadWatch = () => host.removeEventListener('focusin', onFirstFocus);
      }
    }

    return teardown;
  });

  // ── Drag to resize ──────────────────────────────────────────────────────────
  // The wrapper's height is already a persisted, per-execution concern (`shrunkHeight`, see
  // the header comment), and the ResizeObserver on `containerRef` already reflows xterm and
  // tells the PTY about the new geometry — debounced, and applying xterm + backend together
  // so a TUI never reflows to a size the PTY has not been told about. So dragging only has
  // to move the height: everything downstream is existing machinery.
  const MIN_PTY_HEIGHT = 80;
  const MAX_PTY_HEIGHT = 2000;

  let resizingHeight = $state(false);
  let stopHeightDrag: (() => void) | null = null;

  function handleHeightResizeStart(e: MouseEvent) {
    // Fullscreen height is owned by the layout, not by this handle.
    if (isFullscreen || !wrapperRef || destroyed) return;
    e.preventDefault();
    e.stopPropagation();

    // The user is choosing this card's size: the console stops sizing it, and the drag starts from the terminal's
    // own height, not from the card's window onto it.
    if (cardWindowOn) { releaseCardWindow(); onUserSized?.(); }
    else if (cardSize) onUserSized?.();
    const startY = e.clientY;
    const startHeight = wrapperRef.getBoundingClientRect().height;
    // The user is choosing a size now: stop fitting to the output (and keep what is on screen).
    endLiveFit(true);
    userSized = true;
    resizingHeight = true;

    function onMove(ev: MouseEvent) {
      if (!wrapperRef || destroyed) return;
      const next = Math.min(
        MAX_PTY_HEIGHT,
        Math.max(MIN_PTY_HEIGHT, startHeight + (ev.clientY - startY))
      );
      wrapperRef.style.height = `${Math.round(next)}px`;
      // The shrink-to-fit path sets this; a manual drag must clear it or a min-height
      // floor would silently win over the size the user just chose.
      wrapperRef.style.minHeight = 'auto';
    }

    function onUp() {
      finishHeightDrag();
    }

    function finishHeightDrag() {
      window.removeEventListener('mousemove', onMove);
      window.removeEventListener('mouseup', onUp);
      stopHeightDrag = null;
      resizingHeight = false;
      // Persist so the height survives the component being destroyed and rebuilt on a
      // desktop switch — DOM state does not survive that (`.claude/rules/no-dom-state`).
      if (wrapperRef && !destroyed && _executionId) {
        const h = wrapperRef.style.height;
        if (h) desktopStore.updateExecutionRenderState(_executionId, { shrunkHeight: h });
      }
    }

    stopHeightDrag = finishHeightDrag;
    window.addEventListener('mousemove', onMove);
    window.addEventListener('mouseup', onUp);
  }

  // While its text is on a canvas, a copy across blocks asks for it here (block-copy.ts). Once the
  // finished block is shown as text, the text in the DOM is what a selection takes, partly or whole.
  $effect(() => {
    if (!wrapperRef || textShown) return;
    return registerCopySource(wrapperRef, () => (pty ? bufferText(pty.terminal.buffer.active) : ''));
  });

  /** A link in the text view opens the way the canvas's do (linkContext). */
  function openTextLink(event: MouseEvent) {
    const link = linkAt(event);
    if (!link) return;
    event.preventDefault();
    event.stopPropagation();
    if (link.piece.href) void openLink(link.piece.href, linkOrigin(), targetFromModifiers(event));
    else void openPath(link.piece.path!);
  }
  function textLinkMenu(event: MouseEvent) {
    const link = linkAt(event);
    if (!link) return;
    event.preventDefault();
    event.stopPropagation();
    const at = { x: event.clientX, y: event.clientY };
    if (link.piece.href) linkMenu.show(link.piece.href, linkOrigin(), at);
    else linkMenu.showPath(menuLinkOf(link.piece.path!), pathMenuContext(), at, link.el);
  }

  // A drag in flight when the component goes away would otherwise leave two window
  // listeners behind for every resized terminal (`.claude/rules/cleanup-on-destroy`).
  $effect(() => () => stopHeightDrag?.());

</script>

<UnreadTypingStrip executionId={_executionId} />

<!-- svelte-ignore a11y_click_events_have_key_events -->
<!-- svelte-ignore a11y_no_static_element_interactions -->
<div
  class="inline-pty"
  class:fullscreen={isFullscreen}
  class:focused
  class:exited
  class:fits-view={!exited && !isFullscreen && !userSized}
  class:card-glance={cardShown === 'glance'}
  data-card-size={cardShown ?? undefined}
  style:--pty-bg={textTheme.background}
  style:--pty-fg={textTheme.foreground}
  bind:this={wrapperRef}
  onclick={handleContainerClick}
  onfocusin={handleFocusIn}
  onfocusout={handleFocusOut}
  onkeydowncapture={(e) => { if (e.key === 'Enter' && containerRef.contains(e.target as Node)) terminalFiles.offer(filesTerminal, filesManager(), []); }}
>
  <!--
    A pane whose process another window holds goes quiet with nothing on screen to say so — the
    daemon refused this window's attach and the block keeps rendering as if it were live. The
    marker is where the user finds out, and where the takeover lives.
  -->
  {#if processId}
    <PaneInterruptionMarker sessionId={processId} {sessionManagerId} />
  {/if}
  <!-- SPEC §8.2: the secrets this process was started with (names only, from the daemon). -->
  {#if secretBadges.namesFor(processId).length + secretBadges.withheldFor(processId).length > 0}
    {@const secretNames = secretBadges.namesFor(processId)}
    {@const withheld = secretBadges.withheldFor(processId)}
    {@const secretText = [
      secretNames.length > 0 ? `Started with secrets: ${secretNames.join(', ')}.` : '',
      withheld.length > 0 ? `Not given to this agent: ${withheld.join(', ')}. It can use one with bctl secret run; to give it to agents always, change its delivery in Settings > Secrets.` : ''
    ].filter(Boolean).join(' ')}
    <span class="secret-badge" class:withheld={secretNames.length === 0} role="img" data-testid="pty-secret-badge"
      aria-label={secretText} title={secretText}>🔑</span>
  {/if}
  <!-- In the flow, above the terminal: the live fit counts what sits above the terminal, so the
       block grows to show it, and it is gone the moment the program draws. -->
  {#if linkNews}
    <div class="remote-link" class:lost={linkNews.link === 'lost'} role="status" aria-live="polite" data-testid="pty-remote-link"
      data-link={linkNews.link}>{linkNews.text}</div>
  {/if}
  {#if drainHeld && slotCorrelationId}
    <DrainHoldStrip correlationId={slotCorrelationId} program={programName} />
  {:else if slotWaiting && slotCorrelationId}
    <SlotWaitStrip correlationId={slotCorrelationId} program={programName} />
  {:else if waiting}
    <div class="pty-waiting" role="status" aria-live="polite" data-testid="pty-waiting">
      <span class="pty-waiting-dots" aria-hidden="true"><i></i><i></i><i></i></span>
      <span class="pty-waiting-label">{waitLabel}</span>
    </div>
  {/if}
  <div class="pty-container" class:behind-text={textShown} class:readonly={!!readonlyState}
    data-readonly={readonlyState} bind:this={containerRef}></div>
  {#if filesTerminal && !exited}
    <!-- Over the terminal, not in the flow: a small file is there for a moment, and the program must not be resized for it. -->
    <div class="pty-files" data-testid="pty-files"><ChatAttachmentList attachments={terminalFiles.of(filesTerminal)} /></div>
  {/if}
  {#if processId && boundTerminal && !exited}
    <TypingAtCursor {processId} terminal={boundTerminal} wrapper={wrapperRef} ahead={echoAhead?.letters ?? null}
      onalldrawn={() => { if (processId) inputLatency.outputParsed(processId); }} />
  {/if}
  {#if touchFirst && !isFullscreen && cardShown !== 'glance'}
    <!-- A touch-first display has no hover and no right click: this is its way to the screen's links and their menu.
         A 3-line glance is lower than the button, and its first tap opens it to its full size: the button comes then. -->
    <button type="button" class="pty-links-button" data-testid="pty-links-button" aria-label="Links on this screen"
      title="Links on this screen" onclick={(e) => { e.stopPropagation(); linksButton(e); }}>⋯</button>
  {/if}
  {#if textShown && pieces}
    <!-- One terminal row per line; the breaks are text nodes so a selection's text has them. A break
         the terminal made by wrapping is marked, so a copy rejoins the line (block-copy.ts). Its links are
         real ones, with their own keys; the handlers here only catch their clicks. -->
    <!-- svelte-ignore a11y_click_events_have_key_events -->
    <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
    <pre
      class="pty-text"
      data-testid="pty-text"
      style:font-family={typographyStore.current.monoFamily}
      style:font-size="{typographyStore.current.terminalSize}px"
      style:line-height={textLineHeight > 0 ? `${textLineHeight}px` : null}
      style:background={textTheme.background}
      style:color={textTheme.foreground}
      onclick={openTextLink}
      oncontextmenu={textLinkMenu}
      {@attach (pre) => drawPieces(pre, pieces)}
    ></pre>
  {/if}
  {#if spawnFailure}
    <div class="spawn-failure" role="alert">{spawnFailure}</div>
  {/if}
  {#if !isFullscreen}
    <!-- svelte-ignore a11y_no_static_element_interactions -->
    <div
      class="pty-resize-handle"
      class:resizing={resizingHeight}
      onmousedown={handleHeightResizeStart}
      title="Drag to resize terminal"
    ></div>
  {/if}
</div>

<style>
  .pty-links-button {
    position: absolute;
    top: 4px;
    right: 4px;
    z-index: 3;
    min-width: 36px;
    min-height: 36px;
    border-radius: 6px;
    border: 1px solid var(--border-color);
    background: var(--bg-secondary);
    color: var(--text-primary);
    font-size: 18px;
    line-height: 1;
  }
  .pty-files {
    position: absolute;
    top: 0;
    right: 0;
    z-index: 7;
    max-width: 100%;
  }
  .pty-files :global(.attachments) {
    padding-bottom: var(--spacing-sm);
    border: 1px solid var(--border-color);
    border-radius: 0 0 0 6px;
  }
  .secret-badge {
    position: absolute;
    top: 2px;
    right: 6px;
    z-index: 6;
    font-size: 11px;
    line-height: 1;
    opacity: 0.7;
    cursor: default;
    user-select: none;
  }
  .secret-badge.withheld { filter: grayscale(1); }

  /* Inside a selection that runs across blocks: the canvas cannot show the highlight, so the block does. */
  .inline-pty:global(.copy-selected)::after {
    content: '';
    position: absolute;
    inset: 0;
    background: color-mix(in srgb, var(--accent-blue) 22%, transparent);
    pointer-events: none;
    z-index: 5;
  }

  .pty-resize-handle {
    position: absolute;
    left: 0;
    right: 0;
    bottom: 0;
    height: 6px;
    cursor: ns-resize;
    z-index: 6;
  }

  .pty-resize-handle:hover,
  .pty-resize-handle.resizing {
    background-color: var(--accent, #4a9eff);
    opacity: 0.5;
  }

  .spawn-failure {
    padding: 6px 10px;
    color: var(--intent-error);
    background-color: var(--intent-error-bg);
    border-top: 1px solid var(--border-color);
    font-size: 12px;
    white-space: pre-wrap;
  }

  /* A 3-line glance of a card that is not in front: a click or focus brings it to the focused size. */
  .inline-pty.card-glance {
    cursor: pointer;
    border-style: dashed;
  }

  .inline-pty {
    position: relative;
    height: 500px;
    min-height: 100px;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    overflow: hidden;
    margin: var(--spacing-xs) 0;
    transition: border-color 0.15s;
  }

  .remote-link {
    padding: 3px 8px;
    font-size: calc(11 * var(--px));
    color: var(--fg-muted);
    overflow-wrap: anywhere;
  }

  .remote-link.lost { color: var(--tx-error); }

  .pty-waiting {
    display: flex;
    align-items: center;
    gap: 8px;
    height: 22px;
    padding: 0 8px;
    font-size: 11px;
    color: var(--fg-muted);
    overflow: hidden;
    white-space: nowrap;
  }

  .pty-waiting-dots {
    display: inline-flex;
    gap: 3px;
  }

  .pty-waiting-dots i {
    width: 5px;
    height: 5px;
    border-radius: 50%;
    background: var(--accent-blue, var(--accent, #4a9eff));
    animation: pty-waiting-pulse 1.1s ease-in-out infinite;
  }

  .pty-waiting-dots i:nth-child(2) { animation-delay: 0.15s; }
  .pty-waiting-dots i:nth-child(3) { animation-delay: 0.3s; }

  @keyframes pty-waiting-pulse {
    0%, 80%, 100% { opacity: 0.25; transform: scale(0.8); }
    40% { opacity: 1; transform: scale(1); }
  }

  @media (prefers-reduced-motion: reduce) {
    .pty-waiting-dots i { animation: none; opacity: 0.7; }
  }

  /* Fills its box (a full-screen block, a docked panel, a pane of a layout) to the bottom edge:
     no fixed height and no minimum leak in, and the fraction of a row the fit leaves under the
     last row is the terminal's own background, never the app's (pty-fill.test.ts). */
  .inline-pty.fullscreen {
    height: auto;
    flex: 1 1 0;
    min-height: 0;
    background: var(--pty-bg, transparent);
    border: none;
    border-radius: 0;
    margin: 0;
  }

  /* No taller than its pane shows under the terminal's title bar, so the first row of a full-screen program is in
     sight (the title bar sticks to the pane's top, over whatever is scrolled there). The container too: it has a
     height of its own while the block grows with its output, and its size is the program's.
     --view-height, --shelf-took: terminal/follow-end.svelte.ts. Taken off: the title bar, the card's two borders and a touch bar's
     extra pixel, this box's two margins, and the card's margin below. */
  .inline-pty.fits-view {
    --fit: max(100px, calc(var(--view-height, 100000px) + var(--shelf-took, 0px) - 28 * var(--px) - 3px
      - 2 * var(--spacing-xs) - var(--spacing-sm)));
    max-height: var(--fit);
  }
  .inline-pty.fits-view > .pty-container { max-height: calc(var(--fit) - 2px); }

  .inline-pty.focused {
    border-color: var(--accent-blue);
  }

  /* Visible below (a marker under the rows is not cut off), clipped across: a record is drawn at the
     width it ran at, and spilling sideways made the whole output scroll horizontally. */
  .inline-pty.exited {
    opacity: 0.8;
    min-height: 0;
    overflow-x: clip;
    overflow-y: visible;
  }

  /* Read-only: the pointer says so too (selection and scrolling still work). */
  .pty-container.readonly :global(.xterm-screen) {
    cursor: default;
  }

  .pty-container {
    width: 100%;
    height: 100%;
    background: var(--pty-bg, transparent);
    overflow: hidden;
    contain: strict;
    position: relative;
  }

  .exited .pty-container {
    contain: none;
    overflow: visible;
  }

  /* Kept in the layout at its size, so swapping the canvas for the text moves nothing. */
  .pty-container.behind-text {
    visibility: hidden;
  }

  .pty-text {
    position: absolute;
    inset: 0;
    margin: 0;
    padding: 0;
    /* A record, not a scroller (as xterm's own scrollbar below): the block is sized to its rows, and
       a scroller here nested a second pair of scrollbars inside the output's whenever the text was a
       fraction wider than the block. The text stays whole for selection and copy. */
    overflow: hidden;
    white-space: pre;
    tab-size: 8;
    user-select: text;
    cursor: text;
    font-variant-ligatures: none;
  }

  .pty-text :global(a) {
    color: inherit;
    text-decoration: underline dotted;
    cursor: pointer;
  }

  .pty-text :global(a:hover) {
    text-decoration-style: solid;
  }

  /* OSC 133;D exit-status dot: a thin bar down the left edge of the finished command's prompt line. */
  .pty-container :global(.cmd-status) {
    border-left: 3px solid transparent;
    pointer-events: auto;
  }
  .pty-container :global(.cmd-ok) {
    border-left-color: #3fb950;
  }
  .pty-container :global(.cmd-fail) {
    border-left-color: #f85149;
  }

  .inline-pty:not(.exited) .pty-container :global(.xterm) {
    position: absolute;
    inset: 0;
  }

  /* An ended block is a record, not a scroller: xterm's own scrollbar (styled in global.css) is hidden. */
  .exited .pty-container :global(.xterm-scrollable-element > .scrollbar) {
    display: none;
  }
</style>
