/** tests/Statewalk/models/window/opencode-turn.kdl against the window's own chat; this plays the session server. */
import { openOpencodeChat, STOP_SILENCE_MS } from '../opencode-chat';
import type { ProseMessage } from '$lib/stores/ai-chat.svelte';
import type { Scenario, ScenarioHost } from './scenarios';

const FAILURE = 'the provider refused the request';

export const fixture = 'an-opencode-chat-with-a-prompt-sent';

export function start(host: ScenarioHost): Scenario {
  const chat = openOpencodeChat(host);
  chat.created();
  chat.ask('the prompt');
  const { session, kept } = chat;

  return {
    perform(action) {
      switch (action) {
        case 'writes':
        case 'writesLate': chat.writes('Some text'); return true;
        case 'uses':
          chat.update('tool_call', { toolCallId: 'call_one', title: 'bash', kind: 'execute', status: 'pending' });
          chat.hear('acp:toolStart', { toolCallId: 'call_one', toolName: 'bash', args: '{}' });
          return true;
        case 'returns':
          chat.update('tool_call_update', { toolCallId: 'call_one', status: 'completed', title: 'echo one' });
          chat.hear('acp:toolComplete', { toolCallId: 'call_one' });
          return true;
        case 'counts': chat.update('usage_update', { used: 120, size: 100_000, cost: { amount: 0, currency: 'USD' } }); return true;
        case 'stop': chat.stop.stop(); return true;
        case 'staysSilent': host.passTime(STOP_SILENCE_MS); return true;
        case 'ends': chat.ends('completed'); return true;
        case 'endsStopped':
        case 'endsLate': chat.ends('stopped'); return true;
        case 'fails': chat.hear('acp:error', { error: FAILURE }); chat.ends('completed'); return true;
        case 'needsSignIn':
          chat.hear('acp:error', { error: 'Authentication required' });
          chat.ends('completed');
          chat.hear('acp:signedOut', { reason: 'auth-required', agentName: 'OpenCode', loginCommand: 'opencode auth login' });
          return true;
        default: return false;
      }
    },
    observe(instance) {
      switch (instance) {
        case 'turn':
          if (kept.signedOut) return kept.signedOut.loginCommand ? 'SignedOut' : 'signed out, without the command to run';
          if (chat.says(FAILURE)) return session.isProcessing ? 'failed, and still working' : 'Failed';
          if (session.isProcessing) {
            if (chat.says('did not confirm')) return 'BackToLife';
            return chat.sentLast('acp:abort') ? 'Stopping' : 'Running';
          }
          return session.turnAbandoned ? 'LetGo' : 'Ended';
        case 'answer': {
          const text = session.messages.find((m): m is ProseMessage => m.role === 'assistant');
          if (!text) return 'Nothing';
          return text.interrupted ? 'CutOff' : text.isStreaming ? 'Part' : 'Whole';
        }
        case 'call': return !session.stats.toolCalls ? 'None' : session.stats.toolsRunning ? 'Running' : 'Over';
        case 'context': return session.stats.contextTokens === undefined ? 'Unknown' : 'Counted';
        default: throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
