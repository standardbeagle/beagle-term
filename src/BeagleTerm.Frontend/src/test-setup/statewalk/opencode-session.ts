/** tests/Statewalk/models/window/opencode-session.kdl against the window's own chat; this plays the session server. */
import { freshConversationNotice } from '$lib/utils/auto-resume';
import { openOpencodeChat, settings, type OpencodeChat } from '../opencode-chat';
import type { Scenario, ScenarioHost } from './scenarios';

const REFUSED = 'Failed to start ACP agent: ACP error: Incorrect API key provided';
const NO_CHANGE = 'Failed to set model';

export const fixture = 'an-opencode-chat-to-start';

export function start(host: ScenarioHost): Scenario {
  let chat: OpencodeChat | null = null;
  let resuming = false;
  /** opencode runs on the second model. */
  let applied = false;

  return {
    perform(action) {
      switch (action) {
        case 'opens': chat = openOpencodeChat(host); return true;
        case 'resumes': resuming = true; chat = openOpencodeChat(host, { resumeAgentSessionId: 'ses_1' }); return true;
        case 'starts': chat!.created(); return true;
        case 'loads':
          chat!.created({ contextRestored: true });
          chat!.update('user_message_chunk', { content: { type: 'text', text: 'the old prompt' } });
          chat!.writes('The old answer.');
          return true;
        case 'loadRefused': chat!.created({ contextRestored: false }); return true;
        case 'startRefused':
          // The host keeps the agent and binds the chat before it says what is wrong; there are no settings.
          chat!.hear('acp:created', { correlationId: chat!.sentLast('acp:create')!.correlationId });
          chat!.hear('acp:signedOut', { reason: 'auth-required', agentName: 'OpenCode', loginCommand: 'opencode auth login' });
          return true;
        case 'startFails':
          chat!.hear('acp:error', { correlationId: chat!.sentLast('acp:create')!.correlationId, error: REFUSED });
          return true;
        case 'endsEarly': chat!.hear('acp:exited', { correlationId: chat!.sentLast('acp:create')!.correlationId }); return true;
        case 'pick': chat!.change('model', 'stand-in/two'); return true;
        case 'applies': applied = true; chat!.hear('acp:configOptions', { options: settings('two') }); return true;
        case 'refuses': chat!.hear('acp:error', { error: `${NO_CHANGE}: model not found` }); return true;
        default: return false;
      }
    },
    observe(instance) {
      switch (instance) {
        case 'chat': {
          if (!chat) return 'Opened';
          const { session, kept } = chat;
          if (kept.signedOut) return kept.signedOut.loginCommand ? 'SignedOut' : 'signed out, without the command to run';
          if (session.isConnected) return session.isProcessing ? 'at work, and no turn runs' : 'Ready';
          if (chat.says('exited before it finished starting') || chat.says(REFUSED)) return 'Failed';
          const asked = chat.sentLast('acp:create');
          return !asked ? 'nothing was asked of the host' : asked.resumeAgentSessionId ? 'Loading' : 'Starting';
        }
        case 'talk':
          if (!resuming) return 'Empty';
          if (chat!.says(freshConversationNotice('the agent'))) return 'LossSaid';
          if (chat!.session.messages.some((m) => m.role === 'assistant' && m.content === 'The old answer.')) return 'Back';
          return chat!.session.isConnected && !chat!.kept.signedOut ? 'LossUnsaid' : 'Wanted';
        case 'change':
          if (applied) return 'Applied';
          if (chat?.says(NO_CHANGE)) return 'Refused';
          return chat?.sentLast('acp:setConfigOption') ? 'Asked' : 'None';
        case 'picker': {
          const model = chat?.kept.configOptions.find((o) => o.id === 'model')?.currentValue;
          return !model ? 'None' : model === 'stand-in/one' ? 'One' : 'Two';
        }
        default: throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
