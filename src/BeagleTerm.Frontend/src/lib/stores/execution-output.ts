import { flushSync } from 'svelte';
import { on } from '$lib/stores/messages';
import { tryRequest } from '$lib/stores/rpc';
import { perfCommandFirstOutput } from '$lib/perf/perf';
import { environmentStore } from '$lib/stores/environment.svelte';
import { widgetPanelStore } from '$lib/stores/widget-panels.svelte';
import { panelKinds } from '$lib/stores/widget-panel-kinds.svelte';
import { processStore } from '$lib/stores/process.svelte';
import type { createExecutionStops } from './execution-stops.svelte';
import type { TerminalOutput, OutputBlock, ObjectData } from '$lib/types';
import { jumpOf, requestSmartCdJump } from './smart-cd-jumps';
import type { DesktopContext } from './desktop-shared';
import type { createEarlyExecutionEvents } from './early-execution-events';
import { expandObjectsBatch, type SmObjectsPayload } from './object-batch';
import { coalesceText, textRecord } from './text-coalesce';
import { consolePrompts, type ConsolePromptOutcome, type ConsolePromptWire } from './console-prompts.svelte';
import type { SmXrayPayload } from '$lib/types/xray';
import { paneTabs } from './pane-tabs.svelte';
import { widgetTabKey } from '$lib/utils/pane-tabs';

interface SmOutputPayload {
  sessionId: string;
  executionId: string;
  output: OutputBlock | string;
}

/** `sm:outputs` — a batch of an execution's lines, in order (the daemon's OutputLineBatch). */
interface SmOutputsPayload {
  sessionId: string;
  executionId: string;
  outputs: OutputBlock[];
}

interface SmObjectPayload {
  sessionId: string;
  executionId: string;
  data: ObjectData;
}

/** What a command prints, on its way into its block. */
export function createExecutionOutput(
  ctx: DesktopContext,
  stops: Pick<ReturnType<typeof createExecutionStops>, 'isDismissed'>,
  earlyEvents: ReturnType<typeof createEarlyExecutionEvents>
) {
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
  let flushTimer: ReturnType<typeof setTimeout> | null = null;

  // A hidden/minimized window never runs requestAnimationFrame, so rAF-only batching let
  // outputBuffers grow unbounded until sm:complete finally flushed it — a long streaming
  // command left running in a backgrounded window accumulated its entire output in memory.
  const HIDDEN_FLUSH_INTERVAL_MS = 250;
  // Independent of visibility: a single burst this large forces an immediate flush rather than
  // waiting for the next frame/timer tick, so a hot loop cannot outrun the batching window.
  const FORCE_FLUSH_ITEM_THRESHOLD = 500;

  function totalBufferedItems(): number {
    let n = 0;
    for (const buf of outputBuffers.values()) n += buf.items.length;
    return n;
  }

  function clearPendingFlush() {
    if (flushHandle !== null) { cancelAnimationFrame(flushHandle); flushHandle = null; }
    if (flushTimer !== null) { clearTimeout(flushTimer); flushTimer = null; }
    flushScheduled = false;
  }

  function flushOutputBuffers() {
    // Whichever of the two arms fired, the sibling is now moot — cancel it so a late
    // timer does not run an empty flush (and a rAF that fires while hidden does not
    // leave the fallback armed).
    clearPendingFlush();
    if (outputBuffers.size === 0) return;
    const buffers = [...outputBuffers.entries()];
    outputBuffers.clear();
    for (const [executionId, buf] of buffers) {
      if (buf.items.length) ctx.appendOutputToExecution(buf.processId, executionId, coalesceText(buf.items));
    }
  }

  function scheduleFlush() {
    if (flushScheduled) return;
    flushScheduled = true;
    // Arm BOTH. A rAF scheduled while visible never fires if the window hides before the
    // frame — and with nothing else armed, output then waited for the 500-item force
    // threshold or completion. The timer is the fallback for exactly that case; the rAF
    // keeps the visible path frame-aligned, and whichever fires first cancels the other.
    flushHandle = requestAnimationFrame(flushOutputBuffers);
    flushTimer = setTimeout(flushOutputBuffers, HIDDEN_FLUSH_INTERVAL_MS);
  }

  function bufferOutput(processId: string, executionId: string, items: TerminalOutput[]) {
    const buf = outputBuffers.get(executionId);
    if (buf) { for (const it of items) buf.items.push(it); }
    else outputBuffers.set(executionId, { processId, items: [...items] });
    if (totalBufferedItems() >= FORCE_FLUSH_ITEM_THRESHOLD) {
      clearPendingFlush();
      flushOutputBuffers();
      return;
    }
    scheduleFlush();
  }

  // Flush one execution's buffered output immediately, preserving order before
  // its completion is applied so the finished block shows all its output.
  function flushExecution(executionId: string) {
    const buf = outputBuffers.get(executionId);
    if (!buf) return;
    outputBuffers.delete(executionId);
    if (buf.items.length) ctx.appendOutputToExecution(buf.processId, executionId, coalesceText(buf.items));
  }

  /**
   * A row as the block shows it. The smart cd's jump to another host (smart-cd-jumps.ts) is handed to the console that
   * owns the process — which retargets it and runs the cd there — and shown as the one line saying where it went.
   */
  function rowOrJump(processId: string, data: ObjectData): TerminalOutput {
    const jump = jumpOf(data);
    if (!jump || !requestSmartCdJump(processId, data)) return { type: 'object', data };
    return { type: 'text', block: { content: `\u2192 ${jump.display}`, stream: 'stdout', timestamp: new Date().toISOString() } };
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
  function spawnWidgetPanel(sessionId: string, processId: string, object: ObjectData, executionId?: string | null): void {
    const kind = object.widget;
    if (!kind) return;

    const repoPath = object.properties?.RepoPath;
    // Without a repo path there is nothing to pin the panel to, and pinning it to the session's
    // live cwd is exactly the bug this avoids. Render it inline only.
    if (typeof repoPath !== 'string' || repoPath.length === 0) return;

    // Tab or detached: a command still running on a detached desktop keeps its panels.
    const owner = ctx.ownerOf(processId);
    if (!owner) return;

    const target = { sessionManagerId: sessionId, repoPath };
    const data = object.properties ?? {};
    // The durable half of the binding is `processId`: a session manager id is minted per connect, the process
    // id is persisted by the layout, so restore re-derives the session from the process.
    const panel = kind === 'gitHistory'
      // Show-GitHistory names only what to show; the panel fetches it, and one already open keeps its contents meanwhile.
      ? widgetPanelStore.open(owner.desktopId, kind, target, panelKinds.argsOf(kind, data), processId)
      : widgetPanelStore.spawnOrRefresh(owner.desktopId, kind, target, data, processId);
    // The view the user's own line opened: in front also when the pane has shown this panel before.
    const asked = executionId && ctx.getProcessState(processId)?.executions.find((e) => e.id === executionId)?.enhanced;
    if (asked) paneTabs.select(owner.desktopId, processId, widgetTabKey(panel.id));
  }

  /**
   * Draws a command's open prompt in its block: the store learns the question, and the block a record naming it — once,
   * however often the daemon or a reload's list reports it.
   */
  function showPrompt(processId: string, wire: ConsolePromptWire,
      append: (items: TerminalOutput[]) => void = (items) => ctx.appendOutputToExecution(processId, wire.executionId, items)) {
    const known = consolePrompts.get(wire.promptId);
    consolePrompts.opened(wire);
    if (known) return;
    const exec = ctx.getProcessState(processId)?.executions.find((e) => e.id === wire.executionId);
    if (!exec || exec.outputs.some((o) => o.type === 'prompt' && o.promptId === wire.promptId)) return;
    append([{ type: 'prompt', promptId: wire.promptId }]);
    flushSync();
  }

  /**
   * After a reload bound a command still running on `sessionManagerId`, draws the prompts it is still waiting on
   * (`sm:list-prompts`). Nothing open, or a daemon that predates prompts: nothing drawn.
   */
  async function restorePrompts(sessionManagerId: string): Promise<void> {
    const outcome = await tryRequest<{ prompts?: ConsolePromptWire[] }>('sm:list-prompts', { sessionManagerId },
      { resultTypes: ['sm:prompts'] });
    if (!outcome.ok || !Array.isArray(outcome.value.prompts)) return;
    for (const p of outcome.value.prompts) {
      const processId = ctx.getExecutionProcess(p.executionId);
      if (processId) showPrompt(processId, { ...p, sessionId: p.sessionId ?? sessionManagerId });
    }
  }

  /** Everything a running command sends: its lines, its rows, its terminal, its questions. Returns unsub functions. */
  function subscribe(): (() => void)[] {
    const unsubs: (() => void)[] = [];

    unsubs.push(() => {
      clearPendingFlush();
      outputBuffers.clear();
    });

    // sm:* handlers — route session-manager execution output to the same pipeline
    unsubs.push(
      on<SmOutputPayload>('sm:output', function onSmOutput(payload) {
        // A dismissed block's late frames are not applied — see dismissExecution.
        if (stops.isDismissed(payload.executionId)) return;
        perfCommandFirstOutput(payload.executionId);
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return void earlyEvents.hold(payload.executionId, () => onSmOutput(payload));
        bufferOutput(processId, payload.executionId, [textRecord(payload.output)]);
      })
    );

    // sm:outputs — the same lines in batches: one frame is one place in the execution's order, held or buffered whole,
    // as sm:objects is. `1..10000 | % { "line $_" }` used to be 10,000 sm:output frames on every hop.
    unsubs.push(
      on<SmOutputsPayload>('sm:outputs', function onSmOutputs(payload) {
        if (!payload.executionId || !Array.isArray(payload.outputs) || payload.outputs.length === 0) return;
        if (stops.isDismissed(payload.executionId)) return;
        perfCommandFirstOutput(payload.executionId);
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return void earlyEvents.hold(payload.executionId, () => onSmOutputs(payload));
        bufferOutput(processId, payload.executionId, payload.outputs.map((block) => ({ type: 'text' as const, block })));
      })
    );

    unsubs.push(
      on<SmObjectPayload>('sm:object', function onSmObject(payload) {
        if (stops.isDismissed(payload.executionId)) return;
        perfCommandFirstOutput(payload.executionId);
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return void earlyEvents.hold(payload.executionId, () => onSmObject(payload));
        bufferOutput(processId, payload.executionId, [rowOrJump(processId, payload.data)]);
        spawnWidgetPanel(payload.sessionId, processId, payload.data, payload.executionId);
      })
    );

    // sm:objects — a batch of an execution's rows, in order (the daemon's ObjectRowBatch: a 10,000-entry `ls` used to
    // be 10,000 sm:object frames on every hop). One frame is one place in the execution's order, so it is held or
    // buffered whole, exactly as a single row is. Its shared column/action lists are put back on each row first
    // (expandObjectsBatch), so nothing past this line sees the wire's shape.
    unsubs.push(
      on<SmObjectsPayload>('sm:objects', function onSmObjects(payload) {
        if (!payload.executionId || !Array.isArray(payload.data) || payload.data.length === 0) return;
        if (stops.isDismissed(payload.executionId)) return;
        perfCommandFirstOutput(payload.executionId);
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return void earlyEvents.hold(payload.executionId, () => onSmObjects(payload));
        const rows = expandObjectsBatch(payload);
        bufferOutput(processId, payload.executionId, rows.map((data) => rowOrJump(processId, data)));
        for (const data of rows) spawnWidgetPanel(payload.sessionId, processId, data, payload.executionId);
      })
    );

    /**
     * `sm:xray` — what each stage of the command's pipeline emitted, sent once before its `sm:complete`. Kept on
     * the execution (the strip above the result reads it), held like any frame that beats its exec:started.
     */
    unsubs.push(
      on<SmXrayPayload>('sm:xray', function onSmXray(payload) {
        if (!payload.executionId || !Array.isArray(payload.stages)) return;
        if (stops.isDismissed(payload.executionId)) return;
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return void earlyEvents.hold(payload.executionId, () => onSmXray(payload));
        ctx.updateProcessState(processId, (state) => {
          const exec = state.executions.find((e) => e.id === payload.executionId);
          if (exec) exec.xray = { stages: payload.stages, limits: payload.limits };
        });
        flushSync();
      })
    );

    /**
     * `sm:terminal` — a program of a running command needs a terminal (`htop`, `vim`, the `htop` of
     * `clear && htop`). The daemon opened one for the command as a process of its session and runs every
     * such program of the command on it; the block shows it inline, in order with the command's other
     * output, attached rather than spawned. Its process exits when the command ends.
     */
    unsubs.push(
      on<{ sessionId: string; executionId: string; processId: string }>('sm:terminal', function onSmTerminal(payload) {
        if (!payload.executionId || !payload.processId) return;
        if (stops.isDismissed(payload.executionId)) return;
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return void earlyEvents.hold(payload.executionId, () => onSmTerminal(payload));
        // Adopt before rendering: this page never spawned it, so without an entry its input, resize
        // and kill would route to the default session manager rather than the command's host.
        const command = ctx.getProcessState(processId)?.executions
          .find((e) => e.id === payload.executionId)?.command ?? '';
        processStore.adoptProcess(payload.processId, payload.sessionId, command);
        // Where the command ran: the session's directory now, while the command holds it. A terminal
        // born this way (an alias like `cdsp` for claude) had no recorded directory, so its tile and
        // its Desktops row had no project to name and fell back to the raw command line.
        const env = environmentStore.getSessionInfo(payload.sessionId);
        bufferOutput(processId, payload.executionId, [{
          type: 'pty',
          command,
          args: [],
          ...(env?.cwd ? { cwd: env.cwd } : {}),
          ...(env?.cwd && env.repo ? { repo: env.repo } : {}),
          attachSessionId: payload.processId,
          sessionManagerId: payload.sessionId,
          // The user's command started it: it may take the keyboard, as a spawned TUI does.
          fromCommand: true
        }]);
      })
    );

    /**
     * `sm:prompt-opened` — the running command asked the user something (Read-Host, Get-Credential, -Confirm). The
     * question goes into the store, and the block gets a record naming it, in order with the command's other output,
     * where it is answered inline. Held like any frame that beats its exec:started.
     */
    unsubs.push(
      on<{ sessionId: string; executionId: string; prompt: ConsolePromptWire }>('sm:prompt-opened', function onPromptOpened(payload) {
        if (!payload?.executionId || !payload.prompt?.promptId) return;
        if (stops.isDismissed(payload.executionId)) return;
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return void earlyEvents.hold(payload.executionId, () => onPromptOpened(payload));
        // Behind the output the command wrote before it asked (Write-Host "…"; Read-Host): buffered, then flushed now,
        // so the question is on screen at once and in its place.
        showPrompt(processId, { ...payload.prompt, sessionId: payload.prompt.sessionId ?? payload.sessionId }, (items) => {
          bufferOutput(processId, payload.executionId, items);
          flushExecution(payload.executionId);
        });
      })
    );

    /** `sm:prompt-closed` — answered (here or elsewhere), cancelled, timed out, or the command stopped. */
    unsubs.push(
      on<{ promptId: string; outcome: ConsolePromptOutcome; display?: string }>('sm:prompt-closed', (payload) => {
        if (!payload?.promptId) return;
        consolePrompts.closed(payload.promptId, payload.outcome, payload.display);
      })
    );

    return unsubs;
  }

  return { bufferOutput, flushExecution, restorePrompts, subscribe };
}
