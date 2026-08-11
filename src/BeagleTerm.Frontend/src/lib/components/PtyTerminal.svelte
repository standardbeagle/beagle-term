<script lang="ts">
  import { onMount } from 'svelte';
  import ErrorBoundary from '$lib/components/ErrorBoundary.svelte';
  import { Terminal } from '@xterm/xterm';
  import { on } from '$lib/stores/messages';
  import { processStore } from '$lib/stores/process.svelte';
  import { keybindingsStore } from '$lib/stores/keybindings.svelte';
  import { createPtyInstance, calculateDimensions } from '$lib/utils/pty-setup';
  import { createTerminalOutputBatcher } from '$lib/utils/terminal-output-batcher';
  import { perfInputSent, perfOutputReceived } from '$lib/perf/perf';

  // Import xterm.js CSS
  import '@xterm/xterm/css/xterm.css';

  // PTY command types
  type PtyCommandType = 'shell' | 'claude' | 'pilot' | 'edit';

  interface Props {
    command?: string;
    args?: string[];
    name?: string;
    sessionManagerId?: string;
    ptyType?: PtyCommandType;
    onSessionCreated?: (sessionId: string) => void;
    onSessionExited?: (sessionId: string, exitCode: number | null) => void;
    onBufferCapture?: (sessionId: string, ansiBuffer: string, command: string, duration: number, exitCode: number | null) => void;
  }

  let { command, args = [], name, sessionManagerId, ptyType = 'shell', onSessionCreated, onSessionExited, onBufferCapture }: Props = $props();

  /**
   * Resolve the actual command and arguments based on PTY type.
   * - shell: use provided command or default shell
   * - claude: launch 'claude' CLI
   * - edit: resolve to $EDITOR or fallback editors (handled by backend)
   */
  function resolvePtyCommand(): { command?: string; args: string[] } {
    switch (ptyType) {
      case 'claude':
        // Launch Claude CLI - pass through any additional args
        return {
          command: 'claude',
          args: args
        };

      case 'pilot':
        // Launch Copilot CLI - pass through any additional args
        return {
          command: 'copilot',
          args: args
        };

      case 'edit':
        // For edit, we send a special 'edit' command that the backend will resolve
        // The args contain the file path(s) to edit
        return {
          command: '__edit__', // Special marker for backend to resolve editor
          args: args
        };

      case 'shell':
      default:
        // Default shell mode - use provided command or let backend use default shell
        return {
          command: command,
          args: args
        };
    }
  }

  let containerRef: HTMLDivElement;
  let terminal: Terminal | null = $state(null);
  let resizeObserver: ResizeObserver | null = $state(null);
  let resizeTimeoutId: ReturnType<typeof setTimeout> | null = $state(null);
  let layoutRetryTimeoutId: ReturnType<typeof setTimeout> | null = $state(null);
  let resizeObserverDelayId: ReturnType<typeof setTimeout> | null = $state(null);
  let destroyed = false;
  let lastCols: number = $state(0);
  let lastRows: number = $state(0);
  let processId: string | null = $state(null);
  let ignoreResizeUntil: number = $state(0);
  let startTime = new Date();

  // Cached cell dimensions (measured once after terminal opens and fonts load).
  // Cell measurement + column math live in pty-setup.ts (shared with InlinePtyTerminal)
  // so both terminals size identically — single source of truth.
  let cellWidth: number = 0;
  let cellHeight: number = 0;

  // Apply calculated dimensions to terminal
  function fitTerminal(): { cols: number; rows: number } | null {
    if (!terminal || !containerRef) return null;

    const rect = containerRef.getBoundingClientRect();
    if (rect.width < 50 || rect.height < 50) return null;

    const dims = calculateDimensions(terminal, rect.width, rect.height, cellWidth, cellHeight);
    cellWidth = dims.cellWidth;
    cellHeight = dims.cellHeight;

    // Resize the terminal
    terminal.resize(dims.cols, dims.rows);

    return { cols: dims.cols, rows: dims.rows };
  }

  // Debounced resize handler to avoid flooding backend with resize messages
  function handleResize() {
    if (!terminal || !processId) return;

    // Ignore resize events for a period after session creation to let layout stabilize
    if (Date.now() < ignoreResizeUntil) return;

    const rect = containerRef?.getBoundingClientRect();

    // Check container dimensions BEFORE fitting
    if (!rect || rect.width < 100 || rect.height < 100 || rect.width > 2000 || rect.height > 2000) {
      return;
    }

    const result = fitTerminal();
    if (!result) return;

    // Sanity check
    if (result.cols > 200 || result.cols < 20 || result.rows > 150 || result.rows < 10) {
      return;
    }

    // Only send resize if dimensions actually changed
    if (result.cols !== lastCols || result.rows !== lastRows) {
      // Clear any pending resize timeout
      if (resizeTimeoutId !== null) {
        clearTimeout(resizeTimeoutId);
      }

      // Debounce resize messages
      resizeTimeoutId = setTimeout(() => {
        sendResize();
        resizeTimeoutId = null;
      }, 100);
    }
  }

  // Initialize terminal on mount
  onMount(() => {
    // Create terminal via the shared factory: themed by the theme store (so it
    // re-themes live on OS light/dark change), addons loaded, container opened.
    // Single source for PTY terminal config — see uniform-pty-behavior rule.
    const ptyInstance = createPtyInstance(containerRef, (event: KeyboardEvent) => {
      // Let three-tier keybinding events propagate to the global capture handler instead of xterm
      if (keybindingsStore.processKeyEvent(event) !== null) return false;
      return true;
    });
    terminal = ptyInstance.terminal;
    const serializeAddon = ptyInstance.serializeAddon;
    const outputBatcher = createTerminalOutputBatcher((data) => terminal?.write(data));

    if (!sessionManagerId) {
      throw new Error('PtyTerminal requires sessionManagerId');
    }

    let spawnCorrelationId: string | null = null;
    let ourSessionCreated = false;
    let unsubProcessOutput: (() => void) | null = null;

    function setupResizeObserver() {
      const stabilizationDelay = ignoreResizeUntil - Date.now() + 100;
      resizeObserverDelayId = setTimeout(() => {
        if (!destroyed && !resizeObserver && containerRef && processId) {
          resizeObserver = new ResizeObserver(() => {
            handleResize();
          });
          resizeObserver.observe(containerRef);
        }
        resizeObserverDelayId = null;
      }, stabilizationDelay);
    }

    function handleSessionReady() {
      const newIgnoreUntil = Date.now() + 1500;
      if (newIgnoreUntil > ignoreResizeUntil) {
        ignoreResizeUntil = newIgnoreUntil;
      }
      setupResizeObserver();
    }

    async function waitForLayoutAndCreate() {
      if (!terminal || !containerRef) return;

      try {
        await document.fonts.ready;
      } catch {
        // Ignore font loading errors
      }

      cellWidth = 0;
      cellHeight = 0;

      const rect = containerRef.getBoundingClientRect();

      if (rect.width < 100 || rect.height < 100) {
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
      ignoreResizeUntil = Date.now() + 2000;

      const resolved = resolvePtyCommand();
      spawnCorrelationId = processStore.spawnProcess(sessionManagerId!, resolved.command ?? '', lastCols, lastRows, resolved.args);
    }

    requestAnimationFrame(waitForLayoutAndCreate);

    const unsubProcessSpawned = on<{ correlationId: string; processId: string; pid: number; sessionManagerId: string }>('process:spawned', (payload) => {
      if (ourSessionCreated) return;
      if (payload.correlationId !== spawnCorrelationId) return;

      processId = payload.processId;
      ourSessionCreated = true;
      handleSessionReady();

      unsubProcessOutput = processStore.onOutput(payload.processId, (data) => {
        // Scored at arrival, before the batcher: "fe.pty.echo" is wire latency and
        // "fe.pty.batchDelay" is the coalescing cost, so the two stay separable.
        perfOutputReceived(payload.processId);
        outputBatcher.enqueue(data);
      });

      onSessionCreated?.(payload.processId);
    });

    const unsubProcessExited = on<{ processId: string; exitCode: number }>('process:exited', (payload) => {
      if (payload.processId === processId && terminal) {
        outputBatcher.flush();
        if (onBufferCapture) {
          const ansiBuffer = serializeAddon.serialize();
          const duration = Date.now() - startTime.getTime();
          const cmd = command || name || 'shell';
          onBufferCapture(payload.processId, ansiBuffer, cmd, duration, payload.exitCode);
        }

        const exitDisplay = payload.exitCode != null ? `code ${payload.exitCode}` : 'unknown exit code';
        terminal.write(`\r\n\x1b[33m[Process exited with ${exitDisplay}]\x1b[0m\r\n`);
        onSessionExited?.(payload.processId, payload.exitCode);
      }
    });

    terminal.onData((data: string) => {
      if (processId) {
        perfInputSent(processId);
        processStore.sendInput(processId, data, sessionManagerId);
      }
    });

    terminal.focus();

    return () => {
      destroyed = true;

      if (resizeTimeoutId !== null) {
        clearTimeout(resizeTimeoutId);
        resizeTimeoutId = null;
      }
      if (layoutRetryTimeoutId !== null) {
        clearTimeout(layoutRetryTimeoutId);
        layoutRetryTimeoutId = null;
      }
      if (resizeObserverDelayId !== null) {
        clearTimeout(resizeObserverDelayId);
        resizeObserverDelayId = null;
      }

      unsubProcessSpawned();
      unsubProcessExited();
      unsubProcessOutput?.();
      outputBatcher.dispose();

      if (resizeObserver) {
        resizeObserver.disconnect();
        resizeObserver = null;
      }

      if (processId) {
        processStore.killProcess(processId);
      }

      // Disposes the terminal, unregisters it from the theme store, and clears
      // the test-exposure hook (all handled by the factory's dispose()).
      ptyInstance.dispose();
      terminal = null;
    };
  });

  function sendResize() {
    if (!terminal) return;
    const newCols = terminal.cols;
    const newRows = terminal.rows;

    if (newCols > 200 || newCols < 20 || newRows > 150 || newRows < 10) {
      return;
    }

    if (Date.now() < ignoreResizeUntil) {
      return;
    }

    lastCols = newCols;
    lastRows = newRows;

    if (processId) {
      processStore.resizeProcess(processId, newCols, newRows);
    }
  }
</script>

<ErrorBoundary>
  {#snippet fallback(error, reset)}
    <div class="pty-error">
      <div class="pty-error-content">
        <span class="pty-error-icon">!</span>
        <span class="pty-error-title">Terminal crashed</span>
        <pre class="pty-error-message">{error.message}</pre>
        <button type="button" class="pty-error-retry" onclick={reset}>Reconnect</button>
      </div>
    </div>
  {/snippet}
  <div class="pty-terminal" bind:this={containerRef}></div>
</ErrorBoundary>

<style>
  .pty-terminal {
    /* Use flex: 1 instead of height: 100% for proper flex container behavior */
    flex: 1;
    min-height: 0; /* Critical for flex children to shrink properly */
    width: 100%;
    overflow: hidden;
    /* CSS containment for layout optimization */
    contain: strict;
    position: relative;
  }

  /* xterm.js container - use absolute positioning for reliable sizing */
  .pty-terminal :global(.xterm) {
    position: absolute;
    inset: 0;
  }

  .pty-terminal :global(.xterm-viewport) {
    /* Force scrollbar to always be visible for consistent measurements */
    overflow-y: scroll !important;
  }

  /* Match scrollbar styling */
  .pty-terminal :global(.xterm-viewport::-webkit-scrollbar) {
    width: var(--scrollbar-width);
  }

  .pty-terminal :global(.xterm-viewport::-webkit-scrollbar-track) {
    background: var(--bg-primary);
  }

  .pty-terminal :global(.xterm-viewport::-webkit-scrollbar-thumb) {
    background: var(--scrollbar-thumb);
    border-radius: calc(var(--scrollbar-width) / 2);
  }

  .pty-terminal :global(.xterm-viewport::-webkit-scrollbar-thumb:hover) {
    background: var(--scrollbar-thumb-hover);
  }

  .pty-error {
    flex: 1;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--bg-primary);
    min-height: 0;
  }

  .pty-error-content {
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 8px;
    padding: 24px;
    border: 1px solid var(--intent-error);
    border-radius: 6px;
    background-color: color-mix(in srgb, var(--intent-error) 6%, var(--bg-primary));
    max-width: 400px;
    text-align: center;
  }

  .pty-error-icon {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 32px;
    height: 32px;
    border-radius: 50%;
    background-color: var(--intent-error);
    color: white;
    font-size: 1.2em;
    font-weight: 700;
  }

  .pty-error-title {
    color: var(--intent-error);
    font-weight: 600;
    font-size: 1em;
  }

  .pty-error-message {
    font-size: 0.85em;
    color: var(--fg-muted);
    white-space: pre-wrap;
    word-break: break-all;
    max-height: 80px;
    overflow-y: auto;
    width: 100%;
  }

  .pty-error-retry {
    padding: 6px 20px;
    background-color: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    font-size: 0.9em;
    cursor: pointer;
    transition: all 0.15s;
  }

  .pty-error-retry:hover {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
    border-color: var(--fg-muted);
  }
</style>
