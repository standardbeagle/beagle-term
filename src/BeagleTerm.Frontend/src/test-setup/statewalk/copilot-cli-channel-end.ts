/** tests/Statewalk/models/window/copilot-cli-channel-end.kdl against the window's own chat (statewalk-copilot-chat.ts). */
import type { ProseMessage } from '$lib/stores/ai-chat.svelte';
import { openCopilotChat } from '../statewalk-copilot-chat';
import type { Scenario, ScenarioHost } from './scenarios';

const GONE = 'The agent process is no longer running.';

export const fixture = 'a-copilot-chat-whose-agent-ends';

export function start(host: ScenarioHost): Scenario {
  const { session, kept, prompts, copilot, sent, ask, close } = openCopilotChat(host);
  let agent = 'Starting', word = 'None', closed = false, asked = 0, answerAtClose = '';

  function chat(): string {
    if (closed) return 'Closed';
    if (agent !== 'Starting' && session.status === 'Exited' && !copilotOpened) {
      return session.messages.some((m) => m.role === 'system') ? 'NotStarted' : 'ended without a word';
    }
    if (kept.pendingPermission) return session.isConnected ? 'Asking' : 'AskingNobody';
    if (!session.isConnected) return copilotOpened ? (session.isProcessing ? 'gone, and at work' : 'Exited') : 'Starting';
    return session.isProcessing ? 'Working' : 'Ready';
  }

  function answer(): string {
    if (closed) return answerAtClose;
    const said = session.messages.slice(session.messages.findLastIndex((m) => m.role === 'user') + 1)
      .filter((m): m is ProseMessage => m.role === 'assistant');
    if (said.length === 0) return 'None';
    return said.some((m) => m.isStreaming) ? 'Streaming' : 'Finished';
  }

  let copilotOpened = false;
  const fails = () => copilot.failsTurn(GONE);

  return {
    perform(action) {
      switch (action) {
        case 'opens': agent = 'Idle'; copilotOpened = true; copilot.opens(); return true;
        case 'asks': agent = 'InTurn'; ask(`prompt ${++asked}`); return true;
        case 'says': copilot.says('a word '); return true;
        case 'asksPermission': agent = 'Waiting'; copilot.asks(crypto.randomUUID(), false); return true;
        case 'answer': agent = 'InTurn'; prompts.respondPermission('allow_once'); return true;
        case 'ends': agent = 'Idle'; copilot.ends(); return true;
        case 'exitsAtStart':
        case 'exits': agent = 'Gone'; copilot.exits(); return true;
        case 'exitsInTurn': agent = 'Gone'; fails(); copilot.exits(); return true;
        case 'exitsBeforeWord': agent = 'Gone'; word = 'Due'; copilot.exits(); return true;
        case 'turnFails': word = 'Told'; if (!closed) fails(); return true;
        case 'close':
        case 'closeEnded': {
          answerAtClose = answer();
          close();
          closed = true;
          const told = sent.some((m) => m.type === 'acp:close' && m.payload.sessionId === copilot.sessionId);
          if (action === 'close') agent = told ? 'Gone' : 'left running';
          return true;
        }
        default: return false;
      }
    },
    observe(instance) {
      switch (instance) {
        case 'chat': return chat();
        case 'agent': return agent;
        case 'word': return word;
        case 'answer': return answer();
        default: throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
