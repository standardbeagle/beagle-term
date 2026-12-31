/** tests/Statewalk/models/window/copilot-cli-turn.kdl against the window's own chat (statewalk-copilot-chat.ts). */
import type { ProseMessage } from '$lib/stores/ai-chat.svelte';
import { openCopilotChat } from '../statewalk-copilot-chat';
import type { Scenario, ScenarioHost } from './scenarios';

const STOP_CONFIRM_MS = 5_000;
const SUBAGENTS = "the subagent's words";

export const fixture = 'a-copilot-chat-with-a-prompt';

export function start(host: ScenarioHost): Scenario {
  const { session, kept, copilot, sent, ask, stop } = openCopilotChat(host);
  copilot.opens();
  let turn = 'Idle', asked = 0, gaveUp = false;

  /** What the chat has of the last turn. */
  const own = () => session.messages.slice(session.messages.findLastIndex((m) => m.role === 'user') + 1);
  const prose = () => own().filter((m): m is ProseMessage => m.role === 'assistant');

  function answer(): string {
    const said = prose();
    if (said.some((m) => m.content.includes(SUBAGENTS))) return 'Mixed';
    if (said.length === 0) return 'None';
    if (said.some((m) => m.isStreaming)) return 'Streaming';
    return own().some((m) => 'interrupted' in m && m.interrupted) ? 'CutOff' : 'Whole';
  }

  function call(id: string): string {
    const fold = session.turnFolds[String(asked)];
    const row = fold?.rows.find((r) => r.id === id);
    if (!row) return 'None';
    if (row.status === 'completed') return 'Done';
    if (row.status === 'failed') return 'Failed';
    if (row.status === 'interrupted') return 'Interrupted';
    // Nothing marks the calls of a turn the chat gave up on but its own word that it stopped.
    return session.turnAbandoned ? 'Interrupted' : 'Running';
  }

  return {
    perform(action, instance) {
      switch (action) {
        case 'asks':
          asked++;
          turn = 'Running';
          gaveUp = false;
          ask(`prompt ${asked}`);
          return true;
        case 'thinks': copilot.update({ sessionUpdate: 'agent_thought_chunk', content: { type: 'text', text: 'thinking' } }); return true;
        case 'says':
        case 'saysLate': copilot.says('a word '); return true;
        case 'subagentSpeaks':
          for (const sessionUpdate of ['agent_thought_chunk', 'agent_message_chunk'])
            copilot.update({ sessionUpdate, content: { type: 'text', text: SUBAGENTS }, _meta: { 'github.com/copilot': { agentId: 'subagent' } } });
          return true;
        case 'calls': copilot.update({ sessionUpdate: 'tool_call', toolCallId: instance, title: instance, kind: 'execute', status: 'pending' }); return true;
        case 'completes': copilot.update({ sessionUpdate: 'tool_call_update', toolCallId: instance, status: 'completed' }); return true;
        case 'fails': copilot.update({ sessionUpdate: 'tool_call_update', toolCallId: instance, status: 'failed' }); return true;
        case 'stops': {
          const before = sent.filter((m) => m.type === 'acp:abort').length;
          stop();
          turn = sent.filter((m) => m.type === 'acp:abort').length === before + 1 ? 'Cancelling' : 'not told to stop';
          return true;
        }
        case 'waitsTooLong': host.passTime(STOP_CONFIRM_MS + 1); gaveUp = session.turnAbandoned; return true;
        case 'ends':
        case 'endsAnyway': turn = 'Idle'; copilot.ends(); return true;
        case 'endsCancelled': turn = 'Idle'; gaveUp = false; copilot.ends('stopped'); return true;
        case 'refusesPrompt': turn = 'Idle'; copilot.failsTurn('ACP error: Session not found'); return true;
        default: return false;
      }
    },
    observe(instance) {
      switch (instance) {
        case 'chat':
          if (gaveUp) return session.isProcessing || kept.reasoningContent ? 'BackAtWork' : 'GaveUp';
          return session.isProcessing ? 'Working' : 'Ready';
        case 'turn': return turn;
        case 'answer': return answer();
        case 'first':
        case 'second': return call(instance);
        default: throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
