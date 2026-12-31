/**
 * tests/Statewalk/models/window/claude-code-turn.kdl against the parts of a /claude chat. This plays Claude, with the records of
 * 2.1.358 (tests/fixtures/claude-code-channel).
 */
import type { ChatMessage, ToolCallEntry } from '$lib/stores/ai-chat.svelte';
import { answerTo, begins, claudeResult, claudeSays, interruptedNotice, stoppedResult, toolResult, whenReady, type ClaudeRecord } from '../claude-chat-parts';
import type { Scenario, ScenarioHost } from './scenarios';

export const fixture = 'a-claude-chat-with-a-prompt-sent';

const SIGNED_OUT = 'Not logged in · Please run /login';
const OWN = 'The work in the background is done.';

export function start(host: ScenarioHost): Scenario {
  const ready = whenReady(host, (chat) => chat.sends('a prompt'));
  let turn = 'Asked';
  /** How Claude ended the turn. */
  let ended: 'None' | 'Good' | 'Failed' | 'Stopped' = 'None';
  let helper = 'None';
  let messages = 0;
  let calls = 0;
  /** What is being written: its kind, while its record has not come. */
  let writing: 'text' | 'thinking' | null = null;

  const says = (...records: ClaudeRecord[]) => ready().says(...records);
  const event = (e: object): ClaudeRecord => ({ type: 'stream_event', event: e });
  const task = (subtype: string, extra: object): ClaudeRecord => ({ type: 'system', subtype, task_id: 't1', tool_use_id: 'helper', ...extra });

  function piece(kind: 'text' | 'thinking') {
    if (writing !== kind) {
      writing = kind;
      says(event({ type: 'message_start', message: { id: `m${++messages}` } }), event({ type: 'content_block_start', content_block: { type: kind } }));
    }
    says(event({ type: 'content_block_delta', delta: kind === 'text' ? { type: 'text_delta', text: 'Some ' } : { type: 'thinking_delta', thinking: 'Hm ' } }));
  }
  function whole() {
    if (writing === null) messages++;
    says(claudeSays(`m${messages}`, writing === 'thinking' ? { type: 'thinking', thinking: 'Hm, yes.' } : { type: 'text', text: `The whole text ${messages}.` }));
    writing = null;
  }
  function begin(next: string) { turn = next; says(begins(), { type: 'system', subtype: 'status', status: 'requesting' }); }
  function end(how: typeof ended, record: ClaudeRecord) { turn = 'Over'; ended = how; says(record); }
  function startHelper(background: boolean) {
    helper = background ? 'InBackground' : 'Working';
    says(
      claudeSays(`m${++messages}`, { type: 'tool_use', id: 'helper', name: 'Agent', input: { description: 'Look', prompt: 'Look', subagent_type: 'Explore', ...(background ? { run_in_background: true } : {}) } }),
      task('task_started', { description: 'Look', task_type: 'local_agent', is_backgrounded: background }));
    if (background) says(toolResult('helper', false, { tool_use_result: { status: 'async_launched' } }));
  }

  const actions: Record<string, (instance: string) => void> = {
    begins() { begin('Running'); },
    addPrompt() { ready().sends('another prompt'); },
    stop() { turn = 'Stopping'; ready().parts.link.interruptTurn(); },
    confirms() { says(answerTo(ready().asked('interrupt').at(-1)!, { still_queued: [] })); },
    interrupted() {
      turn = 'Interrupted';
      // The text so far comes once more, marked, before the notice.
      if (writing === 'text') says(claudeSays(`m${messages}`, { type: 'text', text: 'Some' }, { aborted: true }));
      writing = null;
      says(interruptedNotice());
    },
    ends() { end('Good', claudeResult({ terminal_reason: 'completed' })); },
    failsAsSuccess() {
      says(claudeSays(`m${++messages}`, { type: 'text', text: SIGNED_OUT }, { error: 'authentication_failed' }));
      end('Failed', claudeResult({ is_error: true, terminal_reason: 'api_error', result: SIGNED_OUT }));
    },
    endsInterrupted() { end('Stopped', stoppedResult()); },
    beginsItself() { helper = 'Done'; begin('OnItsOwn'); },
    saysItself() { says(claudeSays(`m${++messages}`, { type: 'text', text: OWN })); },
    endsItself() { turn = 'Over'; says(claudeResult({ terminal_reason: 'completed' })); },
    thinks() { piece('thinking'); },
    writes() { piece('text'); },
    says: whole,
    uses() { says(claudeSays(`m${++messages}`, { type: 'tool_use', id: `call-${++calls}`, name: 'Bash', input: { command: 'ls' } })); },
    starts() { startHelper(false); },
    startsInBackground() { startHelper(true); },
    works() {
      says(claudeSays('sub-1', { type: 'tool_use', id: 'sub-call', name: 'Read', input: { file_path: '/x' } }, { parent_tool_use_id: 'helper' }));
      says(toolResult('sub-call', false, { parent_tool_use_id: 'helper' }));
    },
    stops() { helper = 'Stopped'; says(task('task_notification', { status: 'stopped', summary: 'Look' }), toolResult('helper', true)); },
    reports() { helper = 'Reported'; says(task('task_notification', { status: 'completed', summary: 'Looked' })); },
    compacts() { says({ type: 'system', subtype: 'status', status: 'compacting' }); },
    compacted() { says({ type: 'system', subtype: 'status', status: null, compact_result: 'success' }, { type: 'system', subtype: 'compact_boundary', compact_metadata: { trigger: 'manual', pre_tokens: 1000 } }); }
  };
  /** Two machines have an action of the same name. */
  const byInstance: Record<string, Record<string, (instance: string) => void>> = {
    call: { returns: () => says(toolResult(`call-${calls}`)), fails: () => says(toolResult(`call-${calls}`, true)) },
    helper: { returns: () => { helper = 'Done'; says(task('task_notification', { status: 'completed', summary: 'Looked' }), toolResult('helper')); } },
    turn: { fails: () => end('Failed', claudeResult({ subtype: 'error_max_turns', is_error: true, terminal_reason: 'max_turns', errors: ['Reached maximum number of turns (1)'] })) }
  };

  const shown = (): ChatMessage[] => ready().session.messages;
  const failureSaid = () => ready().notes().some((n) => n.startsWith('This turn failed'));

  function saying(): string {
    const last = shown().findLast((m) => m.role === 'thinking' || (m.role === 'assistant' && m.content !== SIGNED_OUT && m.content !== OWN));
    if (!last) return 'Nothing';
    const interrupted = last.role === 'thinking' ? last.state === 'interrupted' : writing === null && last.interrupted && last.content.startsWith('Some');
    if (interrupted) return 'CutOff';
    // `isStreaming` stays with a whole text until something comes after it; what tells it from a piece is that it is whole.
    const isWhole = last.role === 'thinking' ? last.state === 'done' : last.content.startsWith('The whole');
    if (isWhole) return turn === 'Over' && last.isStreaming ? 'said, and looks as if more is coming' : 'Said';
    if (!last.isStreaming) return 'half a text, and nothing says so';
    return turn === 'Interrupted' || turn === 'Over' ? 'LooksGoing' : last.role === 'thinking' ? 'Thinking' : 'Writing';
  }

  return {
    perform(action, instance) {
      const act = byInstance[instance]?.[action] ?? actions[action];
      act?.(instance);
      return act !== undefined;
    },
    observe(instance) {
      const chat = ready();
      switch (instance) {
        case 'turn': {
          // Its own turn is not shown as work (coverage.md).
          const works = turn !== 'Over' && turn !== 'OnItsOwn';
          return chat.session.isProcessing === works ? turn : `${turn}, and the chat ${works ? 'is at rest' : 'says that it works'}`;
        }
        case 'saying': return saying();
        case 'call': {
          const last = shown().findLast((m): m is ToolCallEntry => m.role === 'tool' && m.id.startsWith('call-'));
          return last ? { running: 'Running', done: 'Returned', failed: 'Failed', interrupted: 'cut off by the interrupt', denied: 'denied by the user' }[last.state] : 'None';
        }
        case 'helper': {
          const entry = shown().find((m): m is ToolCallEntry => m.role === 'tool' && m.id === 'helper');
          if (!entry) return 'None';
          const goesOn = helper === 'Working' || helper === 'InBackground';
          return (entry.state === 'running') === goesOn ? helper : `${helper}, and shown as ${entry.state}`;
        }
        case 'memory': {
          const note = chat.notes().find((n) => n.startsWith('Compacting') || n.startsWith('Conversation compacted'));
          return !note ? 'Full' : note.startsWith('Compacting') ? 'Compacting' : 'Compacted';
        }
        case 'ending':
          if (ended === 'Good') return failureSaid() ? 'ended well, and called a failure' : 'Good';
          if (ended === 'Failed') return failureSaid() ? 'Failed' : 'FailedUnsaid';
          if (ended === 'Stopped') return failureSaid() ? 'StoppedAsFailure' : 'Stopped';
          return 'None';
        default: throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
