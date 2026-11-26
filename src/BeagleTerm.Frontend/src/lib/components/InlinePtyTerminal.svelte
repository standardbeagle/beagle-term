<script lang="ts">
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
  import { onMount } from 'svelte';
  import { openPage } from '$lib/stores/browser-open';
  import { imagePasteText } from '$lib/stores/image-paste';
  import { createGpuVisibility, type GpuVisibility } from '$lib/terminal/gpu-renderer';
  import { createOutputFlow, type OutputFlow } from '$lib/terminal/output-flow';
  import { ptyReattach } from '$lib/stores/pty-reattach';
  import { createPtyInstance, calculateDimensions, measureCellDimensions, computeShrinkHeight, type PtyInstance } from '$lib/utils/pty-setup';
  import { computeLiveFitHeight, nextMaxCursorY } from '$lib/utils/pty-shrink';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { processStore } from '$lib/stores/process.svelte';
  import { spawnedLaunch, type SpawnedLaunch } from '$lib/stores/launch';
  import { on } from '$lib/stores/messages';
  import { perfEnabled, perfInputSent, perfOutputReceived, perfEchoPainted } from '$lib/perf/perf';
  import { terminalTakesKey } from '$lib/utils/terminal-focus';
  import { getDesktopLifecycle } from '$lib/utils/desktop-lifecycle';
  import { classifyAttachError } from '$lib/utils/pty-attach';
  import { loadXterm, type XtermModule } from '$lib/terminal/xterm-loader';
  import { describeLoadError } from '$lib/utils/lazy-module';
  import PaneInterruptionMarker from './PaneInterruptionMarker.svelte';
  import { secretBadges } from '$lib/stores/secret-badges.svelte';
  import type { ExecutionRenderState } from '$lib/types';

  interface Props {
    command?: string;
    args?: string[];
    host?: string;
    psSessionId?: string;
    attachSessionId?: string;
    sessionManagerId?: string;
    /** Where the process starts (an isolated task's worktree). Applies to a fresh spawn only; a reattach keeps its own. */
    cwd?: string;
    executionId: string;
    isFullscreen?: boolean;
    completed?: boolean;
    refreshToken?: number;
    /** `launch`: what the daemon says it started, on a spawn (never on an attach). */
    onSessionCreated?: (sessionId: string, launch?: SpawnedLaunch) => void;
    onSessionExited?: (sessionId: string, exitCode: number | null) => void;
    onFocus?: () => void;
    onBlur?: () => void;
  }

  let {
    command, args = [], host: _host, psSessionId: _psSessionId, attachSessionId, sessionManagerId, cwd,
    executionId: _executionId, isFullscreen = false, completed = false,
    refreshToken = 0,
    onSessionCreated, onSessionExited, onFocus, onBlur
  }: Props = $props();

  let containerRef: HTMLDivElement;
  let wrapperRef: HTMLDivElement;
  let pty: PtyInstance | null = null;
  let processId: string | null = $state(null);
  secretBadges.ensureSubscribed();
  let exited = $state(false);
  /** Set when the backend could not spawn this process at all (see process:error). */
  let spawnFailure = $state<string | null>(null);
  let focused = $state(false);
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
  let gpuObserver: IntersectionObserver | null = null;
  /** Re-measures the DOM renderer when the terminal gets a box back (`pty.remeasure`). */
  let boxObserver: ResizeObserver | null = null;
  let gpuVisibility: GpuVisibility | null = null;
  let resizeTimeoutId: ReturnType<typeof setTimeout> | null = null;
  let layoutRetryTimeoutId: ReturnType<typeof setTimeout> | null = null;
  /** Fallback kick for the first layout pass when rAF is suspended (hidden document). */
  let layoutKickTimeoutId: ReturnType<typeof setTimeout> | null = null;
  let resizeObserverDelayId: ReturnType<typeof setTimeout> | null = null;
  let effectRefitTimeoutId: ReturnType<typeof setTimeout> | null = null;
  let shrinkTimeoutId: ReturnType<typeof setTimeout> | null = null;
  let destroyed = false;
  let ignoreResizeUntil = 0;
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
  const onDesktopShow = () => {
    if (!pty || !containerRef || destroyed || exited) return;
    cellWidth = 0;
    cellHeight = 0;
    const result = fitTerminal();
    if (result && (result.cols !== lastCols || result.rows !== lastRows)) {
      lastCols = result.cols;
      lastRows = result.rows;
      if (processId) {
        processStore.resizeProcess(processId, lastCols, lastRows);
      }
    }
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
          cellWidth = 0;
          cellHeight = 0;
          const result = fitTerminal();
          if (result && (result.cols !== lastCols || result.rows !== lastRows)) {
            lastCols = result.cols;
            lastRows = result.rows;
            if (processId) {
              processStore.resizeProcess(processId, lastCols, lastRows);
            }
          }
          pty?.terminal.refresh(0, pty.terminal.rows - 1);
        }
      }, 50);
    }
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
    const { usedLines } = computeShrinkHeight(buf, cellHeight, 0, maxCursorY);
    pty.terminal.resize(pty.terminal.cols, usedLines);
    pty.terminal.scrollToTop();
    const core = (pty.terminal as any)?._core;
    const canvasH: number = core?._renderService?.dimensions?.css?.canvas?.height ?? usedLines * cellHeight;
    const style = getComputedStyle(wrapperRef);
    const borderH = parseFloat(style.borderTopWidth) + parseFloat(style.borderBottomWidth);
    const h = `${Math.ceil(canvasH + borderH)}px`;
    wrapperRef.style.height = h;
    wrapperRef.style.minHeight = 'auto';
    // Persist to store so height AND contents survive component destroy/recreate
    const screen = captureScreen();
    desktopStore.updateExecutionRenderState(_executionId, screen ? { shrunkHeight: h, screen } : { shrunkHeight: h });
    if (screen) screenSaved = true;
  }

  /** The terminal's screen as replayable bytes (see ExecutionRenderState.screen). */
  function captureScreen(): ExecutionRenderState['screen'] | undefined {
    if (!pty) return undefined;
    try {
      const marks = pty.promptMarks();
      return { data: pty.serializeAddon.serialize(), cols: pty.terminal.cols, ...(marks.length ? { marks } : {}) };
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
    // A record never streams again: no WebGL context for it (gpu-renderer.ts).
    pty = createPtyInstance(xterm, containerRef, undefined, undefined, false);
    pty.terminal.options.disableStdin = true;
    // The width it was drawn at, so nothing re-wraps; shrinkToContent sets the rows.
    if (screen.cols > 1) pty.terminal.resize(screen.cols, pty.terminal.rows);
    pendingWrites++;
    pty.terminal.write(screen.data, () => {
      pendingWrites--;
      if (destroyed || !pty) return;
      if (screen.marks?.length) pty.restorePromptMarks(screen.marks);
      shrinkToContent();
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

  function wrapperBorderH(): number {
    if (!wrapperRef) return 0;
    const style = getComputedStyle(wrapperRef);
    return (parseFloat(style.borderTopWidth) || 0) + (parseFloat(style.borderBottomWidth) || 0);
  }

  function beginLiveFit(containerHeight: number) {
    if (liveFit || exited || isFullscreen || !wrapperRef || !containerRef || !cellHeight) return;
    liveFit = true;
    liveFullHeight = containerHeight;
    containerRef.style.height = `${containerHeight}px`;
    wrapperRef.style.minHeight = '0';
    wrapperRef.style.height = `${computeLiveFitHeight(1, cellHeight, wrapperBorderH(), containerHeight + wrapperBorderH())}px`;
  }

  // A flood calls back once per parsed chunk — hundreds a second — and growLiveFit scans the buffer
  // from the bottom and touches layout. Its answer only matters once per painted frame.
  let liveFitFrameId: number | null = null;
  function scheduleGrowLiveFit() {
    if (!liveFit || liveFitFrameId !== null || destroyed) return;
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
      gpuVisibility.setVisible(entry.isIntersecting && r.width > 0 && r.height > 0);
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
      if (hadNoBox && !noBox) pty?.remeasure();
      hadNoBox = noBox;
    });
    boxObserver.observe(containerRef);
  }

  function growLiveFit() {
    if (!liveFit || !pty || !wrapperRef || !cellHeight) return;
    const buf = pty.terminal.buffer.active;
    const { usedLines } = computeShrinkHeight(buf, cellHeight, 0, maxCursorY);
    const borderH = wrapperBorderH();
    const next = computeLiveFitHeight(usedLines, cellHeight, borderH, liveFullHeight + borderH, buf.type === 'alternate');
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
    cellsEstimated = !dims.measured;
    pty.terminal.resize(dims.cols, dims.rows);
    return { cols: dims.cols, rows: dims.rows };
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
      if (!processId) { refitOnceMeasured(); return; }
      cellWidth = 0;
      cellHeight = 0;
      const result = fitTerminal();
      if (cellsEstimated) refitOnceMeasured();
      if (!result || (result.cols === lastCols && result.rows === lastRows)) return;
      lastCols = result.cols;
      lastRows = result.rows;
      if (!exited) processStore.resizeProcess(processId, lastCols, lastRows);
    });
  }

  function handleResize() {
    if (!pty || !processId) return;
    if (Date.now() < ignoreResizeUntil) return;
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
    // Reject clearly-bogus transient layout ticks; a wide monitor legitimately
    // exceeds the old 200-col ceiling, so only fence off nonsense values.
    if (dims.cols < 10 || dims.rows < 2 || dims.cols > 1000 || dims.rows > 1000) return;
    if (dims.cols === lastCols && dims.rows === lastRows) return;
    if (resizeTimeoutId !== null) clearTimeout(resizeTimeoutId);
    resizeTimeoutId = setTimeout(() => {
      resizeTimeoutId = null;
      if (!pty || !processId || destroyed) return;
      pty.terminal.resize(dims.cols, dims.rows);
      lastCols = dims.cols;
      lastRows = dims.rows;
      processStore.resizeProcess(processId, dims.cols, dims.rows);
    }, 100);
  }

  onMount(() => {
    let unsubProcessSpawned: (() => void) | null = null;
    let unsubProcessExited: (() => void) | null = null;
    let unsubProcessError: (() => void) | null = null;
    let unsubSpawnFailed: (() => void) | null = null;
    let unsubSpawnResent: (() => void) | null = null;
    let unsubProcessOutput: (() => void) | null = null;
    let unsubReattach: (() => void) | null = null;

    const teardown = () => {
      destroyed = true;
      estimateRefit?.dispose();
      estimateRefit = null;
      if (resizeTimeoutId !== null) clearTimeout(resizeTimeoutId);
      if (layoutRetryTimeoutId !== null) clearTimeout(layoutRetryTimeoutId);
      if (layoutKickTimeoutId !== null) clearTimeout(layoutKickTimeoutId);
      if (resizeObserverDelayId !== null) clearTimeout(resizeObserverDelayId);
      if (effectRefitTimeoutId !== null) clearTimeout(effectRefitTimeoutId);
      if (shrinkTimeoutId !== null) clearTimeout(shrinkTimeoutId);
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
      outputFlow?.end();
      outputFlow = null;
      unsubProcessSpawned?.();
      unsubProcessExited?.();
      unsubProcessError?.();
      unsubSpawnFailed?.();
      unsubSpawnResent?.();
      unsubProcessOutput?.();
      unsubReattach?.();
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
      if (!screenSaved) {
        const screen = captureScreen();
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
      if (renderState?.shrunkHeight && wrapperRef) {
        wrapperRef.style.height = renderState.shrunkHeight;
        wrapperRef.style.minHeight = 'auto';
        exited = true;
      }
      // The process is gone, so there is nothing to attach to: the block's contents are the
      // screen it was left with. Replayed read-only; the store already holds it.
      const screen = renderState?.screen;
      if (screen) {
        exited = true;
        screenSaved = true;
        loadXterm().then(
          (xterm) => { if (!destroyed) replayScreen(xterm, screen); },
          (cause: unknown) => { console.warn('[pty] terminal emulator failed to load', cause); }
        );
      }
      return teardown;
    }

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
        // A link printed on a remote host (a dev server's "Local: http://localhost:5173") is that
        // host's address: forwarded first, then opened in the user's browser.
        onLink: (uri) => { void openPage({ url: uri, sessionManagerId, processId: processId ?? attachSessionId }); },
        // A screenshot pasted here goes to this terminal's host; its path is what the program gets.
        onImagePaste: (image) => {
          // A reattached terminal knows only its process; the desktop says whose it is.
          const source = processId ?? attachSessionId;
          const owner = sessionManagerId ?? (source ? desktopStore.sessionManagerOfSource(source) : undefined);
          void imagePasteText(image, owner).then((text) => {
            if (text && pty && !destroyed) pty.terminal.paste(text);
          });
        },
      });
      watchGpuVisibility();

      let spawnCorrelationId: string | null = null;
      /** This block's own `process:attach`, so its refusal is told apart from another window's. */
      let attachCorrelationId: string | null = null;
      let ourSessionCreated = false;

      function handleSessionReady() {
        const newIgnoreUntil = Date.now() + 1500;
        if (newIgnoreUntil > ignoreResizeUntil) ignoreResizeUntil = newIgnoreUntil;
        setupResizeObserver();
      }

      /** This stream's flow-control acks, made on first use once the process id is known. */
      function flowFor(id: string | null): OutputFlow | null {
        if (!id || exited || destroyed) return null;
        if (!outputFlow) {
          outputFlow = createOutputFlow(
            (bytes) => processStore.ackOutput(id, { bytes }),
            () => processStore.ackOutput(id, { stop: true })
          );
        }
        return outputFlow;
      }

      function handleExit(exitCode: number) {
        exited = true;
        // The program is gone: no reader left to free, and nothing more streams in.
        outputFlow?.end(false);
        outputFlow = null;
        focused = false;
        // shrinkToContent sets the final height itself; just release the live fit's pixel lock.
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
          }
        }
        shrinkTimeoutId = setTimeout(waitAndShrink, 50);
        const sid = processId ?? '';
        onSessionExited?.(sid, exitCode);
      }

      /**
       * A reconnect cut this terminal's stream: the daemon released it when the old link died and
       * delivers nothing until it is attached again (pty-reattach.ts). The attach paints the current
       * screen as if onto a fresh terminal, so the terminal is reset first — through the write
       * queue, so it lands after whatever old output is still being parsed and before the paint.
       */
      function listenForReattach(id: string) {
        unsubReattach?.();
        unsubReattach = ptyReattach.on(id, () => {
          if (destroyed || exited || !pty || processId !== id) return;
          // The daemon turned flow control off with the old claim; the next output starts a new
          // window (flowFor), acked from zero on the new claim.
          outputFlow?.end(false);
          outputFlow = null;
          maxCursorY = 0;
          pendingWrites++;
          pty.terminal.write('\x1bc', () => { pendingWrites--; });
          attachCorrelationId = processStore.attachProcess(id, undefined, lastCols, lastRows);
        });
      }

      function writeOutputData(data: Uint8Array) {
        if (!pty) return;
        // Two distinct latencies: "echo" is bytes-arrived (what the backend can also see the
        // tail of), "paint" is xterm's write callback — the first moment the character is
        // actually on screen. The gap between them is frontend render cost.
        const arrivedAt = perfEnabled() ? performance.now() : 0;
        const sid = processId ?? '';
        perfOutputReceived(sid);
        pendingWrites++;
        const flow = flowFor(processId);
        pty.terminal.write(data, () => {
          pendingWrites--;
          flow?.parsed(data.length);
          if (perfEnabled()) perfEchoPainted(sid, arrivedAt);
          maxCursorY = nextMaxCursorY(maxCursorY, pty!.terminal.buffer.active);
          scheduleGrowLiveFit();
        });
      }

      async function waitForLayoutAndCreate() {
        if (!pty || !containerRef) return;
        try { await document.fonts.ready; } catch {}
        cellWidth = 0;
        cellHeight = 0;
        const rect = containerRef.getBoundingClientRect();
        if (rect.width < 100 || rect.height < 30) {
          if (!destroyed) layoutRetryTimeoutId = setTimeout(waitForLayoutAndCreate, 50);
          return;
        }
        const result = fitTerminal();
        if (!result) {
          if (!destroyed) layoutRetryTimeoutId = setTimeout(waitForLayoutAndCreate, 50);
          return;
        }
        lastCols = result.cols;
        lastRows = result.rows;
        if (cellsEstimated) refitOnceMeasured();
        ignoreResizeUntil = Date.now() + 2000;
        beginLiveFit(rect.height);

        if (attachSessionId) {
          processId = attachSessionId;
          ourSessionCreated = true;
          // Subscribe to output BEFORE attaching: the server replays its buffered scrollback as
          // part of the attach, so the listener must be registered first or the replay is dropped
          // (the attach path previously never subscribed — attaching showed nothing).
          unsubProcessOutput = processStore.onOutput(attachSessionId, (data) => {
            writeOutputData(data);
          });
          // attach, NOT foreground. Only process.attach rebinds the server-side
          // ManagedProcess._attachedClient to this connection; foreground merely flips state and
          // drains into whatever client is bound — which, after an app restart, is nothing at all.
          // Using foreground here is why a restored /claude or htop came back with the right label
          // and a permanently empty terminal. See processStore.attachProcess.
          attachCorrelationId = processStore.attachProcess(attachSessionId, sessionManagerId, lastCols, lastRows);
          listenForReattach(attachSessionId);
          onSessionCreated?.(attachSessionId);
          handleSessionReady();
        } else {
          // A spawn already in flight for this block means this component is the REPLACEMENT for
          // one that asked for it and was unmounted before the reply came back (a foreground
          // switch, a refresh — the window is spawn-latency wide). Adopt its correlation id
          // instead of spawning again: a second process would leave the first running unseen,
          // with nothing holding its id to kill it. The store outlives the component and carries
          // the binding either way (see desktopStore.registerInlineSpawn).
          const adopted = desktopStore.getPendingInlineSpawn(_executionId);
          if (adopted) {
            spawnCorrelationId = adopted;
          } else {
            spawnCorrelationId = processStore.spawnProcess(sessionManagerId!, command ?? '', lastCols, lastRows, args, true, cwd);
            // With what was asked for, so the store can send it again if the daemon answers that it
            // no longer knows the session manager (see desktopStore.respawnAfterSessionManagerGone).
            desktopStore.registerInlineSpawn(_executionId, spawnCorrelationId,
              { command: command ?? '', args, cols: lastCols, rows: lastRows, cwd });
          }
        }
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
        void waitForLayoutAndCreate();
      }
      requestAnimationFrame(startLayout);
      layoutKickTimeoutId = setTimeout(startLayout, 100);

      function setupResizeObserver() {
        const delay = Math.max(0, ignoreResizeUntil - Date.now() + 100);
        resizeObserverDelayId = setTimeout(() => {
          if (!destroyed && !resizeObserver && containerRef && processId) {
            resizeObserver = new ResizeObserver(() => handleResize());
            resizeObserver.observe(containerRef);
          }
          resizeObserverDelayId = null;
        }, delay);
      }

      unsubProcessSpawned = on<{ correlationId: string; processId: string; pid: number; sessionManagerId: string; command?: string; args?: string[]; cwd?: string }>('process:spawned', (payload) => {
        if (ourSessionCreated) return;
        if (payload.correlationId !== spawnCorrelationId) return;

        processId = payload.processId;
        ourSessionCreated = true;
        handleSessionReady();

        unsubProcessOutput = processStore.onOutput(payload.processId, (data) => {
          writeOutputData(data);
        });
        listenForReattach(payload.processId);

        onSessionCreated?.(payload.processId, spawnedLaunch(payload));
      });

      unsubProcessExited = on<{ processId: string; exitCode: number }>('process:exited', (payload) => {
        if (payload.processId === processId && pty) {
          handleExit(payload.exitCode);
        }
      });

      // Spawn failure. Without this the terminal waits forever for a process:spawned
      // that never arrives, leaving an empty PTY pane with no exit code and no
      // explanation — the same blank block for an unknown command, an unregistered
      // session, and an unreachable bridge alike. Match on correlationId so only the
      // component that requested this spawn reacts to it.
      unsubProcessError = on<{ error: string; correlationId?: string; code?: string; processId?: string }>('process:error', (payload) => {
        // An attach's refusal. It used to be ignored (this handler only knew spawns), so a block
        // re-attaching to a process that died while it was unmounted sat live and empty for good.
        // A spawned block attaches too once a reconnect re-attaches it (listenForReattach).
        const attachTarget = attachSessionId ?? (attachCorrelationId ? processId : null);
        if (attachTarget && !exited) {
          const verdict = classifyAttachError(payload, { processId: attachTarget, correlationId: attachCorrelationId });
          if (verdict === 'gone') {
            // The owning host says the process does not exist: end the block, and (through
            // onSessionExited) forget its restore record.
            pty?.terminal.writeln(`\x1b[90m[process no longer running]\x1b[0m`);
            handleExit(-1);
          } else if (verdict === 'failed') {
            // Not proven gone — a transient fault. Say so on the block and keep it.
            pty?.terminal.writeln(`\x1b[31mCould not attach: ${payload.error}\x1b[0m`);
          }
          return;
        }
        if (ourSessionCreated || !spawnCorrelationId) return;
        if (payload.correlationId !== spawnCorrelationId) return;
        // The daemon no longer knows the session manager (it restarted). The store owns that
        // refusal: it rebinds and resends (onInlineSpawnResent below), or ends the block with the
        // error (onInlineSpawnFailed). Acting here too would race it.
        if (payload.code === 'session-manager-gone') return;
        spawnFailure = payload.error;
        pty?.terminal.writeln(`\x1b[31m${payload.error}\x1b[0m`);
        handleExit(-1);
      });

      // The store ended this block's spawn — the link dropped, or the backend went silent past the
      // spawn's deadline. The error is on the block already; stop waiting and close the pane.
      unsubSpawnFailed = desktopStore.onInlineSpawnFailed(_executionId, () => {
        if (ourSessionCreated || !spawnCorrelationId || exited) return;
        spawnCorrelationId = null;
        handleExit(-1);
      });

      // The store sent this block's spawn again after rebinding its process: the reply that binds
      // the terminal now carries the new correlation id.
      unsubSpawnResent = desktopStore.onInlineSpawnResent(_executionId, (correlationId) => {
        if (ourSessionCreated || exited) return;
        spawnCorrelationId = correlationId;
      });

      pty.terminal.onData((data: string) => {
        if (exited) return;
        if (processId) {
          // Stamp before the send so "fe.pty.echo" covers the whole round trip the user
          // feels: serialize → socket → backend → transport → shell → echo back → paint.
          perfInputSent(processId);
          processStore.sendInput(processId, data, sessionManagerId);
        }
      });

      if (!attachSessionId) {
        focused = true;
        pty.terminal.focus();
        onFocus?.();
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

    const startY = e.clientY;
    const startHeight = wrapperRef.getBoundingClientRect().height;
    // The user is choosing a size now: stop fitting to the output (and keep what is on screen).
    endLiveFit(true);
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

  // A drag in flight when the component goes away would otherwise leave two window
  // listeners behind for every resized terminal (`.claude/rules/cleanup-on-destroy`).
  $effect(() => () => stopHeightDrag?.());

</script>

<!-- svelte-ignore a11y_click_events_have_key_events -->
<!-- svelte-ignore a11y_no_static_element_interactions -->
<div
  class="inline-pty"
  class:fullscreen={isFullscreen}
  class:focused
  class:exited
  bind:this={wrapperRef}
  onclick={handleContainerClick}
  onfocusin={handleFocusIn}
  onfocusout={handleFocusOut}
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
  {#if secretBadges.namesFor(processId).length > 0}
    {@const secretNames = secretBadges.namesFor(processId)}
    <span class="secret-badge" role="img" data-testid="pty-secret-badge"
      aria-label={`Started with secrets: ${secretNames.join(', ')}`}
      title={`Started with ${secretNames.join(', ')}`}>🔑</span>
  {/if}
  <div class="pty-container" bind:this={containerRef}></div>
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

  .inline-pty.fullscreen {
    height: auto;
    flex: 1;
    border: none;
    border-radius: 0;
    margin: 0;
  }

  .inline-pty.focused {
    border-color: var(--accent-blue);
  }

  .inline-pty.exited {
    opacity: 0.8;
    min-height: 0;
    overflow: visible;
  }

  .pty-container {
    width: 100%;
    height: 100%;
    overflow: hidden;
    contain: strict;
    position: relative;
  }

  .exited .pty-container {
    contain: none;
    overflow: visible;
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

  .inline-pty:not(.exited) .pty-container :global(.xterm-viewport) {
    overflow-y: scroll !important;
  }

  .exited .pty-container :global(.xterm-viewport) {
    overflow-y: hidden !important;
  }

  .pty-container :global(.xterm-viewport::-webkit-scrollbar) {
    width: var(--scrollbar-width);
  }

  .pty-container :global(.xterm-viewport::-webkit-scrollbar-track) {
    background: var(--bg-primary);
  }

  .pty-container :global(.xterm-viewport::-webkit-scrollbar-thumb) {
    background: var(--scrollbar-thumb);
    border-radius: calc(var(--scrollbar-width) / 2);
  }

  .pty-container :global(.xterm-viewport::-webkit-scrollbar-thumb:hover) {
    background: var(--scrollbar-thumb-hover);
  }
</style>
