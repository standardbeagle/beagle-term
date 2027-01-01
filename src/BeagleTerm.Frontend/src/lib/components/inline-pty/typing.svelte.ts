/** What is typed into the terminal: held until its process is known, then sent in order, and what a refusal of it means. */
import { perfInputSent } from '$lib/perf/perf';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { processStore } from '$lib/stores/process.svelte';
import { readonlyTerminals } from '$lib/stores/readonly-terminals.svelte';
import { listenForTyping, typingQueues, type InputRefusal } from '$lib/stores/typing-queues.svelte';
import { TYPIST, unreadTyping } from '$lib/stores/unread-typing.svelte';
import { echoAheadOf } from '$lib/terminal/echo-ahead.svelte';
import { isUserTyping } from '$lib/terminal/input-activity';
import { inputLatency } from '$lib/terminal/input-latency-reporter';
import { questionAnswersOf, type AnswerName } from '$lib/terminal/question-answers';
import { saidByTerminal } from '$lib/terminal/typing-queue';
import { classifyInputError } from '$lib/utils/pty-attach';
import type { PtyInstance } from '$lib/utils/pty-setup';
import { getConnectionKind } from '$lib/utils/source';
import type { PtyBlock, BlockProps } from './block.svelte';

/** What the other parts of the block do for this one. */
export interface TypingDeps {
  handleExit(exitCode: number | null): void;
}

export function createTyping(block: PtyBlock, props: BlockProps, deps: TypingDeps) {
  /**
   * The correlation ids of this block's recent writes. A refused write comes back as a
   * `process:error` echoing its id and nothing else (the backend never names the process on an
   * input refusal, see ProcessHandler.Scope), so this is how the block hears that what was typed
   * went nowhere. Bounded: only the latest writes can still be answered.
   */
  const inputCorrelations = new Set<string>();
  const INPUT_CORRELATIONS_MAX = 64;
  function sendTyped(id: string, data: string, answers?: AnswerName) {
    const manager = block.routeManager(id);
    unreadTyping.noteTyped({ executionId: props.executionId, processId: id, ownerProcessId: props.ownerProcessId, sessionManagerId: manager, program: block.programName });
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

  /** Letters drawn before their echo, on a Mosh host: it answers late or not at all for a while, and the terminal goes on. */
  const echoAhead = $derived(boundTerminal && getConnectionKind(block.routeManager(block.processId)) === 'mosh' ? echoAheadOf(boundTerminal) : null);
  $effect(() => {
    const echo = echoAhead;
    return () => echo?.dispose();
  });

  /**
   * Keys typed into the terminal before its process is bound — the spawn is still in flight,
   * which on a WSL or SSH host is a round trip or more. They used to be dropped (onData had no
   * process to send them to), so the first characters typed into a fresh `vim` vanished.
   * Held here, all of it, and sent, in order, the moment it binds.
   */
  let pendingInput = '';

  /** The program never started: say that what was held for it went nowhere. */
  function noteNeverSent() {
    if (!pendingInput) return;
    pendingInput = '';
    unreadTyping.neverSent({ executionId: props.executionId, ownerProcessId: props.ownerProcessId, program: block.programName });
  }

  /** Its process is known: what was typed before goes first. */
  function bind(id: string) {
    listenForTyping();
    unbindTyping?.();
    unbindTyping = typingQueues.bind(id, { program: block.programName, manager: () => block.routeManager(id), refused: inputRefused });
    boundTerminal = block.pty?.terminal ?? null;
    const held = pendingInput;
    pendingInput = '';
    if (held) sendTyped(id, held);
  }

  /** What a refused input says about the program. The keys themselves are the queue's (typing-queues.svelte.ts). */
  function inputRefused(payload: InputRefusal) {
    const target = block.processId ?? props.attachSessionId;
    if (!target || block.exited) return;
    const verdict = classifyInputError(payload);
    if (verdict === 'gone') {
      block.pty?.terminal.writeln(`\x1b[90m[process no longer running]\x1b[0m`);
      deps.handleExit(-1);
      unreadTyping.ended(target, false);
    } else if (verdict === 'ended') {
      unreadTyping.ended(target, false);
    } else if (verdict === 'restarted') {
      unreadTyping.ended(target, true);
      desktopStore.reportProcessesLostWithDaemon([target]);
    } else if (verdict === 'undelivered') {
      desktopStore.reportInlineAttachFailure(props.executionId, target, `Input was not delivered: ${payload.error}`);
    }
  }

  /** Takes what the emulator hands over: keys, pastes and its own answers to the program's questions. */
  function listen(terminal: PtyInstance['terminal'], questionAnswers: ReturnType<typeof questionAnswersOf>) {
    terminal.onData((data: string) => {
      const answers = questionAnswers?.nameOf(data);
      if (block.exited) return;
      // The block is up before its process is: hold what is typed until the spawn names it,
      // rather than dropping it (a command typed straight after `/x bash` never ran).
      if (!block.processId) {
        pendingInput += data;
        return;
      }
      // A read-only terminal (fed by a client, docs/features/readonly-terminals.md) sends nothing
      // anywhere — not keys, not xterm's own replies to queries in the feed. A key the user typed
      // raises one brief hint on the block instead of vanishing silently.
      if (readonlyTerminals.swallowInput(block.processId, block.focused && isUserTyping())) return;
      // Stamp before the send so "fe.pty.echo" covers the whole round trip the user
      // feels: serialize → socket → backend → transport → shell → echo back → paint.
      perfInputSent(block.processId);
      // onData also carries xterm's own replies to terminal queries (DA, CPR), which a hidden
      // terminal's batch can provoke: only input from a focused terminal under a key counts.
      if (block.focused && isUserTyping()) inputLatency.inputSent(block.processId);
      sendTyped(block.processId, data, answers);
    });
  }

  function dispose() {
    unbindTyping?.();
    unbindTyping = null;
  }

  return {
    get boundTerminal() { return boundTerminal; },
    get echoAhead() { return echoAhead; },
    get inputCorrelations() { return inputCorrelations; },
    get pendingInput() { return pendingInput; },
    set pendingInput(value: string) { pendingInput = value; },
    bind, listen, inputRefused, noteNeverSent, dispose
  };
}

export type Typing = ReturnType<typeof createTyping>;
