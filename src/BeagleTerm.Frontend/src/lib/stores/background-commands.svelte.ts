/**
 * Commands running in the background of a session (`background:*`), and their output.
 *
 * A store, not a list component: the dock draws each command as an item, in a column that may be closed, collapsed or
 * showing another view, and none of that may lose a completion or a line. The subscriptions live as long as somebody
 * holds `start()` (the dock, always mounted), whatever is drawn.
 */
import { flushSync } from 'svelte';
import type {
  BackgroundProcess,
  BackgroundListPayload,
  BackgroundCompletedPayload,
  BackgroundOutputPayload,
  BackgroundOutputStreamPayload,
  RichTerminalOutput
} from '$lib/types';
import { send, on } from './messages';
import { startPendingAttempt } from './agent-attempt';

const OUTPUT_SILENCE_MS = 20_000;
/** Entries kept per command here; what the page drops is counted with what the host dropped. */
export const MAX_KEPT_OUTPUTS = 2_000;

export interface CommandOutput {
  items: RichTerminalOutput[];
  /** Entries missing from the front: `items` is the tail of the run, not all of it. */
  dropped: number;
  loading: boolean;
  /** Why the last read failed; the next one clears it. */
  error?: string;
}

const NO_OUTPUT: CommandOutput = { items: [], dropped: 0, loading: false };

function createBackgroundCommandsStore() {
  let commands = $state.raw<BackgroundProcess[]>([]);
  let outputs = $state.raw<ReadonlyMap<string, CommandOutput>>(new Map());
  /** Whose output was asked for: streamed lines alone are not the whole run. */
  const read = new Set<string>();
  const waits = new Map<string, () => void>();
  let holders = 0;
  let unsubs: Array<() => void> = [];

  function settle(id: string) {
    waits.get(id)?.();
    waits.delete(id);
  }

  function setOutput(id: string, change: Partial<CommandOutput>) {
    const next = { ...(outputs.get(id) ?? NO_OUTPUT), ...change };
    const over = next.items.length - MAX_KEPT_OUTPUTS;
    outputs = new Map(outputs).set(id, over > 0 ? { ...next, items: next.items.slice(over), dropped: next.dropped + over } : next);
  }

  function dropOutput(id: string) {
    settle(id);
    read.delete(id);
    if (outputs.has(id)) outputs = new Map([...outputs].filter(([k]) => k !== id));
  }

  /** Asks for everything the command has printed; what comes after it streams in. */
  function fetchOutput(id: string) {
    settle(id);
    read.add(id);
    setOutput(id, { loading: true, error: undefined });
    const correlationId = crypto.randomUUID();
    waits.set(id, startPendingAttempt({
      correlationId,
      timeoutMs: OUTPUT_SILENCE_MS,
      onSilence: () => {
        settle(id);
        if (!outputs.get(id)?.loading) return;
        setOutput(id, { loading: false, error: "The backend did not answer with this process's output." });
        flushSync();
      }
    }));
    send('getBackgroundOutput', { processId: id, correlationId });
  }

  const list = () => send('listBackgroundProcesses', {});

  function subscribe() {
    unsubs = [
      on<BackgroundListPayload>('background:list', ({ processes }) => {
        commands = processes;
        const held = new Set(processes.map((p) => p.id));
        for (const id of [...outputs.keys()]) if (!held.has(id)) dropOutput(id);
        flushSync();
      }),
      on<BackgroundCompletedPayload>('background:completed', (p) => {
        commands = commands.map((c) => c.id === p.processId
          ? { ...c, isRunning: false, exitCode: p.exitCode, wasCancelled: p.cancelled, outcome: p.outcome, endTime: c.endTime ?? new Date().toISOString() }
          : c);
        flushSync();
      }),
      on<BackgroundOutputPayload>('background:output', (p) => {
        settle(p.processId);
        setOutput(p.processId, { items: p.outputs, dropped: p.droppedOutputCount ?? 0, loading: false, error: undefined });
        flushSync();
      }),
      // A refusal (the process is gone) is an answer too.
      on<{ processId?: string; error?: string }>('getBackgroundOutput:error', ({ processId: id, error }) => {
        if (!id || !outputs.get(id)?.loading) return;
        settle(id);
        setOutput(id, { loading: false, error: error ?? 'The output could not be read.' });
        flushSync();
      }),
      on<BackgroundOutputStreamPayload>('background:output:stream', (p) => {
        // Nobody reads this command: its output stays with the host until somebody does.
        if (!read.has(p.processId)) return;
        setOutput(p.processId, { items: [...(outputs.get(p.processId)?.items ?? []), p.output] });
        flushSync();
      }),
      // Seen in another window.
      on<{ processId: string }>('background:seen', ({ processId }) => { noteSeen(processId); flushSync(); }),
      on('background:removed', list),
      // Announced, not listed: without this a new command appeared only at the next listing.
      on('background:created', list)
    ];
    list();
  }

  function unsubscribe() {
    for (const id of [...waits.keys()]) settle(id);
    unsubs.forEach((u) => u());
    unsubs = [];
  }

  function noteSeen(id: string) {
    commands = commands.map((c) => (c.id === id ? { ...c, seen: true } : c));
  }

  /** The user has seen how it ended: kept with its record, so a reload does not show it again. */
  function markSeen(id: string) {
    noteSeen(id);
    send('background:markSeen', { processId: id });
  }

  function stop(id: string) {
    send('killBackgroundProcess', { processId: id });
  }

  function remove(id: string) {
    send('removeBackgroundProcess', { processId: id });
    dropOutput(id);
  }

  return {
    get commands(): readonly BackgroundProcess[] {
      return commands;
    },
    outputOf(id: string): CommandOutput {
      return outputs.get(id) ?? NO_OUTPUT;
    },
    /** Reads its output once; the stream keeps it current. */
    read(id: string) {
      if (!read.has(id)) fetchOutput(id);
    },
    /** Reads it again from the start. */
    refresh: fetchOutput,
    markSeen,
    stop,
    remove,
    start(): () => void {
      if (holders++ === 0) subscribe();
      let stopped = false;
      return () => {
        if (stopped) return;
        stopped = true;
        if (--holders === 0) unsubscribe();
      };
    },
    /** Test reset. */
    reset() {
      unsubscribe();
      holders = 0;
      commands = [];
      outputs = new Map();
      read.clear();
    }
  };
}

export const backgroundCommands = createBackgroundCommandsStore();
