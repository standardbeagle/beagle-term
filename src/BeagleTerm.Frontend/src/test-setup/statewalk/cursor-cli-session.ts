/**
 * tests/Statewalk/models/window/cursor-cli-session.kdl against the real session link, lifecycle and stream. This plays Cursor CLI and
 * the session daemon, whose handshake with it the window does not see.
 */
import { send } from '$lib/stores/messages';
import { freshConversationNotice } from '$lib/utils/auto-resume';
import { openAcpChat } from '../acp-chat-window';
import type { Scenario, ScenarioHost } from './scenarios';

const OLD_CONVERSATION = '6f0c1d5e-0000-4000-8000-000000000001';
const MODES = [{ value: 'agent', name: 'Agent' }, { value: 'plan', name: 'Plan' }, { value: 'ask', name: 'Ask' }];

const TRUST = 'Failed to start ACP agent: ACP error: Workspace Trust Required';

export const fixture = 'cursor-cli-starting';

export function start(host: ScenarioHost): Scenario {
  const chat = openAcpChat(host, 'cursor', { resumeAgentSessionId: OLD_CONVERSATION });
  const { session, kept } = chat;
  chat.mount();
  if (chat.sent.find((m) => m.type === 'acp:create')?.payload.resumeAgentSessionId !== OLD_CONVERSATION)
    throw new Error('the chat did not ask for the old conversation');

  /** How far the daemon is with Cursor. */
  let daemon: 'Started' | 'Loading' | 'SettingUp' | 'Idle' | 'SignedOut' | 'Distrusted' | 'Gone' = 'Started';
  let mode = 'agent';
  let asked = false;

  function settings() {
    chat.deliver('acp:configOptions', {
      options: [{ id: 'mode', name: 'Mode', category: 'mode', type: 'select', currentValue: mode, options: MODES }], skipsQuestions: null
    });
  }

  function signedOut() {
    // A kept session: the chat is bound first, and is told then.
    chat.created({ contextRestored: false });
    chat.deliver('acp:signedOut', {
      reason: 'auth-required', agentId: 'cursor', agentName: 'Cursor', loginCommand: 'agent login',
      methods: [{ id: 'cursor_login', name: 'Cursor Login' }], message: 'Run `agent login`, then Retry.'
    });
  }

  function dies() {
    daemon = 'Gone';
    const asked = chat.sent.find((m) => m.type === 'acp:create')!;
    host.link.deliver({ type: 'acp:exited', payload: { sessionId: chat.sessionId, correlationId: asked.payload.correlationId } });
  }

  /** The daemon gives up the create with the agent's own reason. */
  function refused(error: string) {
    const asked = chat.sent.find((m) => m.type === 'acp:create')!;
    host.link.deliver({ type: 'acp:error', payload: { sessionId: chat.sessionId, correlationId: asked.payload.correlationId, error } });
  }

  const has = (text: string) => session.messages.some((m) => m.content.includes(text));

  function shown(): string {
    if (kept.signedOut) return session.isProcessing ? 'Working' : 'NeedsUser';
    if (session.status === 'Exited' || (daemon === 'Distrusted' && !session.isConnected && has(TRUST))) return 'Ended';
    if (!session.isConnected) return 'Starting';
    return session.isProcessing ? 'Working' : 'Ready';
  }

  function history(): string {
    if (daemon !== 'Idle') return 'Unknown';
    const saidLost = has(freshConversationNotice('the agent'));
    if (has('an old question') && has('an old answer')) return saidLost ? 'restored, and said to be lost' : 'Restored';
    return saidLost ? 'SaidLost' : 'Unsaid';
  }

  function shownMode(): string {
    const value = kept.configOptions.find((o) => o.id === 'mode')?.currentValue ?? 'agent';
    if (value !== mode) return value === 'plan' ? 'Assumed' : `the chat shows ${value}, and Cursor is in ${mode}`;
    if (value === 'plan') return 'Plan';
    return asked ? 'AskedForPlan' : 'Agent';
  }

  return {
    perform(action) {
      switch (action) {
        case 'initialized': daemon = 'Loading'; return true;
        case 'loadRefused': daemon = 'SettingUp'; return true;
        case 'loaded':
          daemon = 'Idle';
          // The daemon holds what comes during the handshake back until the chat is bound.
          chat.created({ contextRestored: true });
          chat.deliver('acp:update', { kind: 'user_message_chunk', update: { content: { type: 'text', text: 'an old question' } } });
          chat.deliver('acp:update', { kind: 'agent_message_chunk', update: { content: { type: 'text', text: 'an old answer' } } });
          chat.deliver('acp:delta', { content: 'an old answer' });
          settings();
          chat.idle();
          return true;
        case 'created':
          daemon = 'Idle';
          chat.created({ contextRestored: false });
          settings();
          return true;
        case 'refusedSignIn': daemon = 'SignedOut'; signedOut(); return true;
        case 'refusedTrust': daemon = 'Distrusted'; refused(TRUST); return true;
        case 'diesStarted':
        case 'diesSettingUp': dies(); return true;
        case 'lists':
          chat.deliver('acp:update', {
            kind: 'available_commands_update', update: { availableCommands: [{ name: 'copy-request-id', description: 'Copy the last request ID' }] }
          });
          return true;
        case 'choosePlan':
          asked = true;
          // AcpChat's setConfigOption.
          send('acp:setConfigOption', { sessionId: chat.sessionId, optionId: 'mode', value: 'plan' });
          return true;
        case 'acceptsPlan': asked = false; mode = 'plan'; settings(); return true;
        case 'refusesPlan':
          asked = false;
          chat.deliver('acp:error', { error: 'The agent did not take the setting.' });
          return true;
        case 'changesItself':
          mode = 'agent';
          chat.deliver('acp:update', { kind: 'current_mode_update', update: { currentModeId: 'agent' } });
          settings();
          return true;
        default: return false;
      }
    },
    observe(instance) {
      switch (instance) {
        case 'session': return daemon;
        case 'chat': return shown();
        case 'history': return history();
        case 'commands': return kept.activity.commands.length === 1 ? 'Listed' : 'Unlisted';
        case 'mode': return shownMode();
        default: throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
