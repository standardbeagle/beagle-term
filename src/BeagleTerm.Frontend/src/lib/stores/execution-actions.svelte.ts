/**
 * Execution actions store — execute commands, manage AI/PTY executions,
 * render state, xterm snapshots, and terminal message subscriptions.
 */
import { flushSync } from 'svelte';
import { send, on } from '$lib/stores/messages';
import {
  perfCommandSubmitted,
  perfCommandStarted,
  perfCommandFirstOutput,
  perfCommandComplete,
} from '$lib/perf/perf';
import { environmentStore } from '$lib/stores/environment.svelte';
import { widgetPanelStore } from '$lib/stores/widget-panels.svelte';
import type { OutputBlock as DesktopOutputBlock } from '$lib/types/desktop';
import type { Execution, ExecutionRenderState, TerminalStartedPayload, TerminalOutputPayload, TerminalObjectsPayload, TerminalErrorPayload, TerminalCompletePayload, TerminalClearPayload, TerminalOutput, OutputBlock, ObjectData } from '$lib/types';
import type { DesktopContext } from './desktop-shared';
import { appendExecution } from './desktop-shared';

interface SmOutputPayload {
  sessionId: string;
  executionId: string;
  output: OutputBlock;
}

interface SmObjectPayload {
  sessionId: string;
  executionId: string;
  data: ObjectData;
}

interface SmCompletePayload {
  sessionId: string;
  executionId: string;
  exitCode: number;
  cwd?: string;
}

interface SmExecStartedPayload {
  sessionId: string;
  executionId: string;
  clientExecutionId?: string;
}

interface SmExecErrorPayload {
  sessionId: string;
  executionId: string;
  error: string;
}

export function createExecutionActions(ctx: DesktopContext) {

  function execute(command: string, bashMode = true) {
    const foregroundProcessId = ctx.getForegroundProcessId();
    if (!command.trim() || !foregroundProcessId) return;
    const desktop = ctx.getActiveDesktop();
    const proc = desktop?.processes.find((p) => p.id === foregroundProcessId);
    if (!proc?.sessionId) return;

    const trimmed = command.trim();

    const pendingId = `pending-${crypto.randomUUID()}`;
    const pendingExecution: Execution = {
      id: pendingId,
      command: trimmed,
      sessionId: proc.sessionId,
      sessionManagerId: proc.sessionManagerId,
      startTime: new Date(),
      outputs: []
    };

    ctx.setExecutionProcess(pendingId, foregroundProcessId);
    ctx.updateProcessState(foregroundProcessId, (s) => {
      appendExecution(s, pendingExecution);
      s.pendingCommandQueue.push(pendingId);
      s.historyIndex = s.history.length + 1;
    });

    if (!proc.sessionManagerId) {
      throw new Error(`Process ${foregroundProcessId} has no sessionManagerId — cannot execute`);
    }

    perfCommandSubmitted();
    send('sm:exec', {
      sessionManagerId: proc.sessionManagerId,
      command: trimmed,
      bashMode,
      executionId: pendingId
    });
    setInput('');
  }

  function cancel() {
    const foregroundProcessId = ctx.getForegroundProcessId();
    if (!foregroundProcessId) return;
    const state = ctx.getProcessState(foregroundProcessId);
    if (!state || state.activeExecutionIds.length === 0) return;
    const desktop = ctx.getActiveDesktop();
    const proc = desktop?.processes.find((p) => p.id === foregroundProcessId);
    if (!proc?.sessionId) return;

    if (!proc.sessionManagerId) {
      throw new Error(`Process ${foregroundProcessId} has no sessionManagerId — cannot cancel`);
    }

    const executionId = state.activeExecutionIds[state.activeExecutionIds.length - 1];
    send('sm:cancel', { sessionManagerId: proc.sessionManagerId, executionId });
  }

  function clear() {
    const foregroundProcessId = ctx.getForegroundProcessId();
    if (!foregroundProcessId) return;
    flushSync(() => {
      ctx.updateProcessState(foregroundProcessId, (s) => { s.executions = []; });
    });
  }

  function setInput(value: string) {
    const foregroundProcessId = ctx.getForegroundProcessId();
    if (!foregroundProcessId) return;
    ctx.updateProcessState(foregroundProcessId, (s) => { s.inputBuffer = value; });
  }

  function markBackgrounded(executionId: string) {
    const foregroundProcessId = ctx.getForegroundProcessId();
    const processId = ctx.getExecutionProcess(executionId) ?? foregroundProcessId;
    if (!processId) return;
    ctx.updateProcessState(processId, (state) => {
      const exec = state.executions.find((e) => e.id === executionId);
      if (exec) {
        exec.endTime = new Date();
        exec.backgrounded = true;
      }
      state.activeExecutionIds = state.activeExecutionIds.filter((id) => id !== executionId);
    });
    ctx.deleteExecutionProcess(executionId);
  }

  function addSystemMessage(command: string, message: string, kind: 'info' | 'error') {
    const foregroundProcessId = ctx.getForegroundProcessId();
    if (!foregroundProcessId) return;
    const now = new Date();
    const desktop = ctx.getActiveDesktop();
    const proc = desktop?.processes.find((p) => p.id === foregroundProcessId);
    const execution: Execution = {
      id: `system-${now.getTime()}`,
      command,
      sessionId: proc?.sessionId ?? '',
      startTime: now,
      endTime: now,
      outputs: [{ type: kind, message }]
    };
    ctx.updateProcessState(foregroundProcessId, (state) => {
      appendExecution(state, execution);
    });
  }

  function addSystemInfo(command: string, message: string) {
    addSystemMessage(command, message, 'info');
  }

  /** Add an error-styled system message (e.g. unknown slash command). */
  function addSystemError(command: string, message: string) {
    addSystemMessage(command, message, 'error');
  }

  function createAiExecution(command: string): string | null {
    const foregroundProcessId = ctx.getForegroundProcessId();
    if (!foregroundProcessId) return null;
    const now = new Date();
    const executionId = `ai-${now.getTime()}`;
    const desktop = ctx.getActiveDesktop();
    const proc = desktop?.processes.find((p) => p.id === foregroundProcessId);
    const execution: Execution = {
      id: executionId,
      command,
      sessionId: proc?.sessionId ?? '',
      startTime: now,
      outputs: [{ type: 'ai-response' as const, content: '', done: false }]
    };
    ctx.updateProcessState(foregroundProcessId, (state) => {
      appendExecution(state, execution);
    });
    return executionId;
  }

  function updateAiExecution(executionId: string, content: string, done: boolean) {
    for (const [processId] of ctx.processStateEntries()) {
      const state = ctx.getProcessState(processId);
      if (!state) continue;
      const exec = state.executions.find(e => e.id === executionId);
      if (exec) {
        ctx.updateProcessState(processId, (s) => {
          const e = s.executions.find(e => e.id === executionId);
          if (!e) return;
          const aiOutput = e.outputs.find(o => o.type === 'ai-response');
          if (aiOutput && aiOutput.type === 'ai-response') {
            aiOutput.content = content;
            aiOutput.done = done;
          }
          if (done) {
            e.endTime = new Date();
          }
        });
        return;
      }
    }
  }

  function updateExecutionRenderState(
    executionId: string,
    update: Partial<ExecutionRenderState>,
  ) {
    for (const [processId] of ctx.processStateEntries()) {
      const state = ctx.getProcessState(processId);
      if (!state) continue;
      const exec = state.executions.find(e => e.id === executionId);
      if (exec) {
        ctx.updateProcessState(processId, (s) => {
          const e = s.executions.find(e => e.id === executionId);
          if (!e) return;
          e.renderState = { ...e.renderState, ...update };
        });
        return;
      }
    }
  }

  function getExecutionRenderState(executionId: string): ExecutionRenderState | undefined {
    for (const [, state] of ctx.processStateEntries()) {
      const exec = state.executions.find(e => e.id === executionId);
      if (exec) return exec.renderState;
    }
    return undefined;
  }

  function createPtyExecution(
    command: string,
    ptyInfo: { command?: string; args: string[]; host?: string; psSessionId?: string; attachSessionId?: string; sessionManagerId?: string }
  ): string | null {
    const foregroundProcessId = ctx.getForegroundProcessId();
    if (!foregroundProcessId) return null;
    return createPtyExecutionForProcess(foregroundProcessId, command, ptyInfo);
  }

  /**
   * Same as {@link createPtyExecution} but targets an explicit process rather than
   * the active desktop's foreground one. Restore reattaches PTYs on every desktop,
   * including the ones that are not currently on screen.
   */
  function createPtyExecutionForProcess(
    processId: string,
    command: string,
    ptyInfo: { command?: string; args: string[]; host?: string; psSessionId?: string; attachSessionId?: string; sessionManagerId?: string }
  ): string | null {
    const foregroundProcessId = processId;
    if (!ctx.getProcessState(foregroundProcessId)) return null;

    const now = new Date();
    const executionId = `pty-${crypto.randomUUID()}`;

    const execution: Execution = {
      id: executionId,
      command,
      sessionId: ctx.getActiveSessionId() ?? '',
      startTime: now,
      outputs: [{
        type: 'pty' as const,
        command: ptyInfo.command,
        args: ptyInfo.args,
        host: ptyInfo.host,
        psSessionId: ptyInfo.psSessionId,
        attachSessionId: ptyInfo.attachSessionId,
        sessionManagerId: ptyInfo.sessionManagerId
      }]
    };

    ctx.updateProcessState(foregroundProcessId, (state) => {
      appendExecution(state, execution);
    });

    // Bind the execution to its owning process. Without this the PTY block is
    // unattributable — desktopStore.recordInlinePtySession() cannot tell which
    // desktop owns the terminal, so the session is never recorded for restore.
    ctx.setExecutionProcess(executionId, foregroundProcessId);

    return executionId;
  }

  /**
   * Renders a tombstone where a terminal used to be.
   *
   * A session lost to a daemon restart keeps its desktop linkage (see the restore path in
   * desktop.svelte.ts), but there is nothing live to attach to, so without this the pane simply
   * would not appear and the loss would still be invisible in the place the user is looking. The
   * block is closed immediately — it is a record of something that ended, not a running terminal.
   */
  function createLostSessionExecution(
    processId: string,
    command: string,
    message: string
  ): string | null {
    if (!ctx.getProcessState(processId)) return null;

    const now = new Date();
    const executionId = `lost-${crypto.randomUUID()}`;

    const execution: Execution = {
      id: executionId,
      command,
      sessionId: ctx.getActiveSessionId() ?? '',
      startTime: now,
      endTime: now,
      outputs: [{ type: 'error', message }]
    };

    ctx.updateProcessState(processId, (state) => {
      appendExecution(state, execution);
    });
    ctx.setExecutionProcess(executionId, processId);

    return executionId;
  }

  function completePtyExecution(executionId: string, exitCode: number | null | undefined) {
    for (const [processId] of ctx.processStateEntries()) {
      const state = ctx.getProcessState(processId);
      if (!state) continue;
      const exec = state.executions.find(e => e.id === executionId);
      if (exec) {
        ctx.updateProcessState(processId, (s) => {
          const e = s.executions.find(e => e.id === executionId);
          if (e) {
            e.endTime = new Date();
            e.exitCode = exitCode ?? undefined;
          }
        });
        return;
      }
    }
  }

  function createXtermSnapshot(
    desktopId: string,
    processId: string,
    command: string,
    duration: number,
    exitCode: number | null,
    ansiBuffer: string
  ) {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop) return;

    const snapshot: DesktopOutputBlock = {
      id: crypto.randomUUID(),
      type: 'xterm-snapshot',
      processId,
      timestamp: new Date().toISOString(),
      snapshot: {
        command,
        duration,
        exitCode,
        ansiBuffer
      }
    };

    ctx.updateDesktop(desktopId, (d) => ({
      ...d,
      outputStream: [...d.outputStream, snapshot]
    }));
  }

  /**
   * Spawn (or refresh) the widget panel for an object the backend marked as widget-renderable.
   *
   * The binding is taken from the object itself: `sessionId` is the session that produced it, and
   * `RepoPath` is the working tree it describes at the moment it was produced. Neither is read from
   * the active desktop or the session's *current* cwd — those move, and a panel that followed them
   * would silently start reporting on a different repository under an unchanged title.
   *
   * So `git status`, `cd ../other`, `git status` yields two panels, not one that changed meaning.
   */
  function spawnWidgetPanel(sessionId: string, processId: string, object: ObjectData): void {
    const kind = object.widget;
    if (!kind) return;

    const repoPath = object.properties?.RepoPath;
    // Without a repo path there is nothing to pin the panel to, and pinning it to the session's
    // live cwd is exactly the bug this avoids. Render it inline only.
    if (typeof repoPath !== 'string' || repoPath.length === 0) return;

    const desktop = ctx.getDesktops().find((d) => d.processes.some((p) => p.id === processId));
    if (!desktop) return;

    widgetPanelStore.spawnOrRefresh(
      desktop.id,
      kind,
      { sessionManagerId: sessionId, repoPath },
      object.properties ?? {},
      // The durable half of the binding: a session manager id is minted per connect, the process
      // id is persisted by the layout, so restore re-derives the session from the process.
      processId
    );
  }

  /** Subscribe to terminal:* message events. Returns unsub functions. */
  function subscribeTerminalEvents(): (() => void)[] {
    const unsubs: (() => void)[] = [];

    // --- Streamed-output coalescing ----------------------------------------
    // A single command can stream hundreds of output/object messages (e.g. `ls`
    // of a large directory streams one sm:object per entry). Appending each one
    // immediately is O(n²): appendOutputToExecution copies the whole outputs
    // array per item AND triggers a full reactive re-render of the execution
    // list each time — which freezes the tab for big listings. Coalesce items
    // per execution and flush once per animation frame so a burst collapses into
    // a handful of appends. Completion flushes synchronously (see flushExecution).
    const outputBuffers = new Map<string, { processId: string; items: TerminalOutput[] }>();
    let flushScheduled = false;
    let flushHandle: ReturnType<typeof requestAnimationFrame> | null = null;

    function flushOutputBuffers() {
      flushScheduled = false;
      flushHandle = null;
      if (outputBuffers.size === 0) return;
      const buffers = [...outputBuffers.entries()];
      outputBuffers.clear();
      for (const [executionId, buf] of buffers) {
        if (buf.items.length) ctx.appendOutputToExecution(buf.processId, executionId, buf.items);
      }
    }

    function bufferOutput(processId: string, executionId: string, items: TerminalOutput[]) {
      const buf = outputBuffers.get(executionId);
      if (buf) { for (const it of items) buf.items.push(it); }
      else outputBuffers.set(executionId, { processId, items: [...items] });
      if (!flushScheduled) {
        flushScheduled = true;
        flushHandle = requestAnimationFrame(flushOutputBuffers);
      }
    }

    // Flush one execution's buffered output immediately, preserving order before
    // its completion is applied so the finished block shows all its output.
    function flushExecution(executionId: string) {
      const buf = outputBuffers.get(executionId);
      if (!buf) return;
      outputBuffers.delete(executionId);
      if (buf.items.length) ctx.appendOutputToExecution(buf.processId, executionId, buf.items);
    }

    unsubs.push(() => {
      if (flushHandle !== null) { cancelAnimationFrame(flushHandle); flushHandle = null; }
      flushScheduled = false;
      outputBuffers.clear();
    });

    unsubs.push(
      on<TerminalStartedPayload>('terminal:started', (payload) => {
        const { executionId, command, sessionId } = payload;
        perfCommandStarted(executionId);
        const match = ctx.findProcessBySessionId(sessionId);
        if (!match) return;

        ctx.setExecutionProcess(executionId, match.processId);

        flushSync(() => {
          ctx.updateProcessState(match.processId, (state) => {
            // Check if execution with this ID already exists (prevent duplicates)
            if (state.executions.some((e) => e.id === executionId)) {
              return;
            }

            if (state.pendingCommandQueue.length > 0) {
              const pendingId = state.pendingCommandQueue.shift()!;
              const pendingExec = state.executions.find((e) => e.id === pendingId);
              if (pendingExec) {
                ctx.deleteExecutionProcess(pendingId);
                ctx.setExecutionProcess(executionId, match.processId);
                // If an execution with executionId already exists, drop the pending
                // duplicate rather than creating two entries with the same id.
                const collision = state.executions.find((e) => e !== pendingExec && e.id === executionId);
                if (collision) {
                  state.executions = state.executions.filter((e) => e !== pendingExec);
                } else {
                  pendingExec.id = executionId;
                  pendingExec.sessionId = sessionId;
                  pendingExec.startTime = new Date();
                  state.activeExecutionIds.push(executionId);
                }
                return;
              }
            }

            const execution: Execution = {
              id: executionId,
              command,
              sessionId,
              startTime: new Date(),
              outputs: []
            };
            appendExecution(state, execution);
            state.activeExecutionIds.push(executionId);
          });
        });
      })
    );

    unsubs.push(
      on<TerminalOutputPayload>('terminal:output', (payload) => {
        perfCommandFirstOutput(payload.executionId);
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return;
        bufferOutput(processId, payload.executionId, [
          { type: 'text', block: payload.output }
        ]);
      })
    );

    unsubs.push(
      on<TerminalObjectsPayload>('terminal:objects', (payload) => {
        perfCommandFirstOutput(payload.executionId);
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return;
        const items: TerminalOutput[] = payload.objects.map((obj) => ({ type: 'object' as const, data: obj }));
        bufferOutput(processId, payload.executionId, items);
      })
    );

    unsubs.push(
      on<TerminalErrorPayload>('terminal:error', (payload) => {
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return;
        bufferOutput(processId, payload.executionId, [
          { type: 'error', message: payload.error }
        ]);
      })
    );

    unsubs.push(
      on<TerminalCompletePayload>('terminal:complete', (payload) => {
        perfCommandComplete(payload.executionId);
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return;

        // Drain buffered streamed output before applying completion.
        flushExecution(payload.executionId);

        flushSync(() => {
          ctx.updateProcessState(processId, (state) => {
            const exec = state.executions.find((e) => e.id === payload.executionId);
            if (exec) {
              exec.endTime = new Date();
              exec.exitCode = payload.exitCode;
              exec.cancelled = payload.cancelled;
            }
            state.activeExecutionIds = state.activeExecutionIds.filter((id) => id !== payload.executionId);
          });
        });

        ctx.deleteExecutionProcess(payload.executionId);

        for (const desktop of ctx.getDesktops()) {
          const proc = desktop.processes.find((p) => p.id === processId);
          if (proc?.sessionId) {
            send('getHistory', { sessionId: proc.sessionId });
            break;
          }
        }
      })
    );

    unsubs.push(
      on<TerminalClearPayload>('terminal:clear', (payload) => {
        // flushSync: emptying executions from a WebSocket on() handler without it leaves the
        // signal updated but the DOM stale until some unrelated event (a click, a keystroke,
        // the NEXT command) happens to flush it — so `cls` looked like it did nothing, then
        // appeared to work retroactively. See .claude/rules/flush-sync.md.
        const sessionId = payload?.sessionId;
        if (!sessionId) {
          const foregroundProcessId = ctx.getForegroundProcessId();
          if (foregroundProcessId) {
            flushSync(() => {
              ctx.updateProcessState(foregroundProcessId, (state) => { state.executions = []; });
            });
          }
          return;
        }

        const match = ctx.findProcessBySessionId(sessionId);
        if (!match) {
          // The id-space mismatch trap: a clear addressed to a session we cannot map must
          // still clear the terminal the user is looking at, not silently do nothing.
          const foregroundProcessId = ctx.getForegroundProcessId();
          if (foregroundProcessId) {
            flushSync(() => {
              ctx.updateProcessState(foregroundProcessId, (state) => { state.executions = []; });
            });
          }
          return;
        }

        flushSync(() => {
          ctx.updateProcessState(match.processId, (state) => { state.executions = []; });
        });
      })
    );

    // sm:exec:started — remap pending execution to server-assigned executionId.
    // Uses clientExecutionId (the pending id echoed back by the backend) to find the
    // owning process directly, avoiding incorrect routing when multiple tabs share
    // the same session manager.
    unsubs.push(
      on<SmExecStartedPayload>('sm:exec:started', (payload) => {
        const { sessionId, executionId, clientExecutionId } = payload;
        perfCommandStarted(executionId);

        // Prefer direct lookup via the client-assigned pending id for precise routing.
        // Fall back to sessionManagerId lookup for older backends that don't echo clientExecutionId.
        let processId: string | undefined = clientExecutionId
          ? ctx.getExecutionProcess(clientExecutionId)
          : undefined;
        if (!processId) {
          const match = ctx.findProcessBySessionManagerId(sessionId);
          if (!match) return;
          processId = match.processId;
        }

        ctx.setExecutionProcess(executionId, processId);

        flushSync(() => {
          ctx.updateProcessState(processId!, (state) => {
            // Check if execution with this ID already exists (prevent duplicates)
            if (state.executions.some((e) => e.id === executionId)) {
              return;
            }

            // Find the pending execution by clientExecutionId first, then queue order
            const pendingId = clientExecutionId ?? state.pendingCommandQueue[0];
            if (pendingId) {
              const queueIdx = state.pendingCommandQueue.indexOf(pendingId);
              const pendingExec = state.executions.find((e) => e.id === pendingId);
              if (pendingExec && queueIdx >= 0) {
                state.pendingCommandQueue.splice(queueIdx, 1);
                ctx.deleteExecutionProcess(pendingId);
                ctx.setExecutionProcess(executionId, processId!);
                const collision = state.executions.find((e) => e !== pendingExec && e.id === executionId);
                if (collision) {
                  state.executions = state.executions.filter((e) => e !== pendingExec);
                } else {
                  pendingExec.id = executionId;
                  pendingExec.startTime = new Date();
                  state.activeExecutionIds.push(executionId);
                }
                return;
              }
            }

            const execution: Execution = {
              id: executionId,
              command: '',
              sessionId,
              startTime: new Date(),
              outputs: []
            };
            appendExecution(state, execution);
            state.activeExecutionIds.push(executionId);
          });
        });
      })
    );

    // sm:* handlers — route session-manager execution output to the same pipeline
    unsubs.push(
      on<SmOutputPayload>('sm:output', (payload) => {
        perfCommandFirstOutput(payload.executionId);
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return;
        bufferOutput(processId, payload.executionId, [
          { type: 'text', block: payload.output }
        ]);
      })
    );

    unsubs.push(
      on<SmObjectPayload>('sm:object', (payload) => {
        perfCommandFirstOutput(payload.executionId);
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return;
        bufferOutput(processId, payload.executionId, [
          { type: 'object', data: payload.data }
        ]);
        spawnWidgetPanel(payload.sessionId, processId, payload.data);
      })
    );

    unsubs.push(
      on<SmExecErrorPayload>('sm:exec:error', (payload) => {
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return;
        bufferOutput(processId, payload.executionId, [
          { type: 'error', message: payload.error }
        ]);
      })
    );

    unsubs.push(
      on<SmCompletePayload>('sm:complete', (payload) => {
        perfCommandComplete(payload.executionId);
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return;

        // Drain any buffered streamed output before applying completion so the
        // finished block renders all of its output.
        flushExecution(payload.executionId);

        flushSync(() => {
          ctx.updateProcessState(processId, (state) => {
            const exec = state.executions.find((e) => e.id === payload.executionId);
            if (exec) {
              exec.endTime = new Date();
              exec.exitCode = payload.exitCode;
            }
            state.activeExecutionIds = state.activeExecutionIds.filter((id) => id !== payload.executionId);
          });
        });

        ctx.deleteExecutionProcess(payload.executionId);

        // Refresh command history so ArrowUp can recall what was just run. The legacy
        // terminal:complete path did this; sm:complete did not, so once execution moved to
        // the daemon `state.history` stayed empty forever and history recall was dead.
        for (const desktop of ctx.getDesktops()) {
          const proc = desktop.processes.find((p) => p.id === processId);
          if (proc?.sessionId) {
            send('getHistory', { sessionId: proc.sessionId });
            break;
          }
        }

        // Keep the status bar cwd in sync after each command (e.g. `cd`). The
        // session server tracks cwd per command and returns it on sm:complete;
        // it's the authoritative value for the session that actually ran the
        // command. (A getEnvironment refresh is unreliable here — the env
        // context and the sm execution session can diverge by id.) Without this
        // the sm:exec path never updates per-session cwd and the status bar
        // freezes at the value captured when the session was created.
        if (payload.cwd) {
          const proc = ctx.getDesktops().flatMap((d) => d.processes).find((p) => p.id === processId);
          const sessionId = proc?.sessionId;
          const cwd = payload.cwd;
          // setCwd mutates environmentStore $state from a WebSocket on() handler, so
          // it must run inside flushSync — otherwise the status-bar/prompt cwd doesn't
          // repaint until the next Svelte-driven event (flush-sync rule).
          if (sessionId) flushSync(() => environmentStore.setCwd(sessionId, cwd));
        }
      })
    );

    return unsubs;
  }

  return {
    execute,
    cancel,
    clear,
    setInput,
    markBackgrounded,
    addSystemInfo,
    addSystemError,
    createAiExecution,
    updateAiExecution,
    updateExecutionRenderState,
    getExecutionRenderState,
    createPtyExecution,
    createPtyExecutionForProcess,
    createLostSessionExecution,
    completePtyExecution,
    createXtermSnapshot,
    subscribeTerminalEvents
  };
}
