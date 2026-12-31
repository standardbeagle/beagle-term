/**
 * tests/Statewalk/models/window/cursor-cli-turn.kdl against the real chat session, stream and session link. This plays Cursor CLI,
 * the session daemon (its queue and its record of the turn's tool calls), and the chat's composer and Stop button.
 */
import { openAcpChat } from '../acp-chat-window';
import type { Scenario, ScenarioHost } from './scenarios';

const ANSWER = 'The notes are sorted.', MORE = ' And one more thing.', LIMIT = 'Upgrade your plan to continue';
const FIRST = 'Sort the notes', SECOND = 'Now the pictures';
const TITLE = 'Sorting notes';
const TOOL: Record<string, string> = { pending: 'Pending', in_progress: 'Running', completed: 'Finished', interrupted: 'CutOff' };

export const fixture = 'cursor-cli-working';

export function start(host: ScenarioHost): Scenario {
  const chat = openAcpChat(host, 'cursor');
  chat.mount();
  chat.created();
  const { session, kept } = chat;

  /** What Cursor did with its first and second prompt. */
  let first: 'Unsent' | 'Working' | 'Done' | 'Stopped' = 'Unsent';
  let second: 'Unsent' | 'Queued' | 'Working' | 'Done' = 'Unsent';
  let thought = false, saidLate = false;
  /** The daemon's record of the turn's tool calls. */
  const calls = new Map<string, string>();
  const queued = { id: crypto.randomUUID(), text: SECOND };

  function fold(state: 'running' | 'completed' | 'stopped') {
    chat.deliver('acp:turnFold', {
      fold: {
        ordinal: 1, state, startedAt: Date.now(), endedAt: state === 'running' ? null : Date.now(), elapsedMs: 0, counts: {},
        rows: [...calls].map(([id, status]) => ({ id, kind: id === 'shell' ? 'execute' : 'search', title: id, status, afterSeg: 0 })),
        rowsOmitted: 0, segments: []
      }
    });
  }

  function call(id: string, status: string) {
    calls.set(id, status);
    chat.deliver('acp:update', status === 'pending'
      ? { kind: 'tool_call', update: { toolCallId: id, title: id, status } }
      : { kind: 'tool_call_update', update: { toolCallId: id, status } });
    if (status === 'pending') chat.deliver('acp:toolStart', { toolCallId: id, toolName: id, args: '{}' });
    if (status === 'completed') chat.deliver('acp:toolComplete', { toolCallId: id });
    fold('running');
  }

  function firstEnds(how: 'Done' | 'Stopped') {
    first = how;
    if (how === 'Stopped') for (const [id, status] of calls) if (status !== 'completed') calls.set(id, 'interrupted');
    fold(how === 'Done' ? 'completed' : 'stopped');
    chat.idle();
  }

  function says(content: string) {
    chat.deliver('acp:update', { kind: 'agent_message_chunk', update: { content: { type: 'text', text: content } } });
    chat.deliver('acp:delta', { content });
  }

  const answer = () => session.messages.find((m) => m.role === 'assistant');
  const users = () => session.messages.filter((m) => m.role === 'user').map((m) => m.content);

  function text(): string {
    const said = answer();
    if (!said) return 'None';
    if (said.content === LIMIT) return 'LimitSaid';
    if (said.content !== ANSWER) return 'Revived';
    if (saidLate) return 'Withheld';
    if (said.isStreaming) return 'Streaming';
    return said.interrupted ? 'Cut' : 'Whole';
  }

  function firstPrompt(): string {
    if (first !== 'Working') return first;
    if (session.turnAbandoned) return 'GivenUp';
    return chat.sent.some((m) => m.type === 'acp:abort') ? 'Stopping' : 'Working';
  }

  function secondPrompt(): string {
    const waits = kept.queue.items.some((i) => i.id === queued.id);
    if (second === 'Queued') return waits && !users().includes(SECOND) ? 'Queued' : 'not shown as waiting';
    if (second === 'Unsent') return waits ? 'Queued' : 'Unsent';
    return !waits && users().filter((u) => u === SECOND).length === 1 ? second : 'not in the chat once';
  }

  return {
    perform(action, instance) {
      switch (action) {
        case 'send': first = 'Working'; chat.prompt(FIRST); return true;
        case 'ends': firstEnds('Done'); return true;
        case 'stop': chat.stop(); return true;
        case 'stopped':
        case 'stoppedLate': firstEnds('Stopped'); return true;
        case 'giveUp':
          // AiChat's Stop, once the daemon was silent too long, and AcpChat's `onStopSettled`.
          session.settleTurnLocally('Stopped.');
          kept.pendingPermission = null;
          kept.reasoningContent = '';
          return true;
        case 'queue':
          second = 'Queued';
          chat.deliver('acp:queue', { queue: { items: [queued], paused: false } });
          return true;
        case 'handOver':
          second = 'Working';
          chat.deliver('acp:queue', { queue: { items: [], paused: false }, sent: queued });
          chat.turnBegan();
          return true;
        case 'secondEnds': second = 'Done'; chat.idle(); return true;
        case 'speaks': says(ANSWER); return true;
        case 'saysLimit': says(LIMIT); firstEnds('Done'); return true;
        case 'speaksLate': saidLate = true; says(MORE); return true;
        case 'thinks': thought = true; chat.deliver('acp:reasoning', { content: 'Let me see.' }); return true;
        case 'announces': call(instance, 'pending'); return true;
        case 'starts': call(instance, 'in_progress'); return true;
        case 'finishes': call(instance, 'completed'); return true;
        case 'names':
          chat.deliver('acp:update', { kind: 'session_info_update', update: { title: TITLE } });
          return true;
        default: return false;
      }
    },
    observe(instance) {
      switch (instance) {
        case 'first': return firstPrompt();
        case 'second': return secondPrompt();
        case 'chat': return session.isProcessing ? 'Busy' : 'Ready';
        case 'text': return text();
        case 'thought': return kept.reasoningContent ? 'Shown' : thought ? 'Cleared' : 'None';
        case 'title': return kept.activity.title === TITLE ? 'Named' : 'Unnamed';
        case 'shell':
        case 'search': {
          const row = Object.values(session.turnFolds)[0]?.rows.find((r) => r.id === instance);
          return row ? TOOL[row.status] ?? row.status : 'Unseen';
        }
        default: throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
