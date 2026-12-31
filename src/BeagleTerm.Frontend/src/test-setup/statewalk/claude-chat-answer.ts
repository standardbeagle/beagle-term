/**
 * tests/Statewalk/models/window/claude-chat-answer.kdl against the transcript of a /claude chat (claude-transcript.ts,
 * chat-turns.ts), with the records Claude Code sends.
 */
import type { ChatMessage, ProseMessage, ToolCallEntry } from '$lib/stores/ai-chat.svelte';
import { createClaudeTranscript, type ClaudeTranscriptRecord } from '$lib/stores/claude-transcript';
import { classifyClaudeMessage } from '$lib/utils/claude-messages';
import type { Scenario } from './scenarios';

const WHOLE = 'The whole answer.';
const HALF = 'The whole';

export const fixture = 'a-claude-chat-with-one-answer-given';

export function start(): Scenario {
  const transcript = createClaudeTranscript();
  let messages: ChatMessage[] = [];
  let turn = 'Running';
  let nextShown = false;

  const hear = (...records: object[]) => {
    for (const record of records) messages = transcript.apply(messages, classifyClaudeMessage(record) as ClaudeTranscriptRecord);
  };
  const ask = (content: string) => { messages = [...messages, { id: content, role: 'user', content, timestamp: new Date() }]; };
  const event = (e: object) => ({ type: 'stream_event', event: e });
  const says = (id: string, content: object, extra: object = {}) =>
    ({ type: 'assistant', message: { id, content: [content], stop_reason: null }, ...extra });
  const result = (input: number, output: number, extra: object = {}) =>
    ({ type: 'result', subtype: 'success', is_error: false, usage: { input_tokens: input, output_tokens: output }, ...extra });

  ask('first prompt');
  hear(says('m1', { type: 'text', text: 'The first answer.' }), result(10, 20));
  ask('second prompt');

  const own = () => messages.slice(messages.findIndex((m) => m.id === 'second prompt'));
  const prose = () => own().find((m): m is ProseMessage => m.role === 'assistant');
  const call = () => own().find((m): m is ToolCallEntry => m.role === 'tool');

  function answer(): string {
    const entry = prose();
    if (!entry) return 'Nothing';
    if (entry.content === WHOLE) return 'Whole';
    if (entry.interrupted) return 'CutOff';
    return entry.isStreaming ? 'Part' : 'LooksFinished';
  }

  return {
    perform(action) {
      switch (action) {
        case 'writes':
          if (!prose()) hear(event({ type: 'message_start', message: { id: 'm2' } }), event({ type: 'content_block_start', content_block: { type: 'text' } }));
          hear(event({ type: 'content_block_delta', delta: { type: 'text_delta', text: 'The ' } }));
          return true;
        case 'says': hear(says('m2', { type: 'text', text: WHOLE })); return true;
        case 'uses': hear(says('m2', { type: 'tool_use', id: 't1', name: 'Bash', input: { command: 'ls' } })); return true;
        case 'returns':
          hear({ type: 'user', message: { role: 'user', content: [{ type: 'tool_result', tool_use_id: 't1', content: 'ok' }] } });
          return true;
        case 'overtake': ask('third prompt'); nextShown = true; return true;
        case 'interrupted':
          turn = 'Interrupted';
          if (answer() === 'Part') hear(says('m2', { type: 'text', text: HALF }, { aborted: true }));
          hear({ type: 'user', message: { role: 'user', content: [{ type: 'text', text: '[Request interrupted by user]' }] } });
          return true;
        case 'ends': turn = 'Ended'; hear(result(30, 40)); return true;
        case 'endsInterrupted':
          turn = 'Ended';
          hear(result(0, 0, { subtype: 'error_during_execution', is_error: true, terminal_reason: 'aborted_streaming' }));
          return true;
        default: return false;
      }
    },
    observe(instance) {
      switch (instance) {
        case 'turn': return turn;
        case 'answer': return answer();
        case 'call': {
          const entry = call();
          return !entry ? 'None' : { running: 'Running', done: 'Returned', interrupted: 'Stopped', failed: 'Failed', denied: 'Denied' }[entry.state];
        }
        case 'next': return nextShown ? 'Shown' : 'NotSent';
        case 'mark': {
          const marked = messages.filter((m) => m.interrupted);
          if (marked.length > 1) return 'more than one mark';
          return !marked.length ? 'None' : marked[0].id === 'third prompt' ? 'OnTheNext' : own().includes(marked[0]) ? 'OnTheTurn' : 'on an earlier turn';
        }
        case 'figures': {
          const earlier = (messages[1] as ProseMessage).usage;
          return earlier?.inputTokens === 10 && earlier.outputTokens === 20 ? 'Kept' : 'Overwritten';
        }
        default: throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
