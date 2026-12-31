/**
 * tests/Statewalk/models/window/cursor-cli-channel-end.kdl against the real session link, lifecycle and stream. This plays Cursor CLI and
 * the session daemon, which ends the program when the window closes the chat.
 */
import { openAcpChat } from '../acp-chat-window';
import type { Scenario, ScenarioHost } from './scenarios';

const SWITCHED = 'Your team has switched to Example. Create a new session to continue.';
const REQUEST = 'edit';

export const fixture = 'cursor-cli-going-away';

export function start(host: ScenarioHost): Scenario {
  const chat = openAcpChat(host, 'cursor');
  chat.mount();
  chat.created();
  const { session, kept } = chat;

  let program: 'Running' | 'Exited' | 'Ended' = 'Running';
  let shown: 'Shown' | 'Hidden' | 'Closed' = 'Shown';
  let prompted = false, answeredPrompt = false, asked = false, answered = false, switched = false;

  host.link.sent = (message) => {
    chat.sent.push(message);
    if (message.type === 'acp:close' && message.payload.sessionId === chat.sessionId && program === 'Running') program = 'Ended';
    if (message.type === 'acp:permissionResponse' && message.payload.requestId === REQUEST) answered = true;
  };

  function exits() {
    program = 'Exited';
    chat.deliver('acp:exited');
  }

  function turn(): string {
    if (!prompted) return 'Idle';
    if (answeredPrompt) return session.isProcessing ? 'still working' : 'Over';
    return session.isProcessing ? 'Working' : 'CutOff';
  }

  function question(): string {
    if (kept.pendingPermission?.requestId === REQUEST && shown !== 'Closed') return 'Shown';
    if (!asked) return 'Unasked';
    return answered ? 'Answered' : 'TakenDown';
  }

  return {
    perform(action) {
      switch (action) {
        case 'send': prompted = true; chat.prompt('Sort the notes'); return true;
        case 'ends': answeredPrompt = true; chat.deliver('acp:idle'); return true;
        case 'asks':
          asked = true;
          chat.asksPermission(REQUEST, 'Edit notes.md', [{ optionId: 'allow-once', name: 'Allow once', kind: 'allow_once' }]);
          return true;
        case 'answer': chat.prompts.respondPermission('allow-once'); return true;
        case 'exits':
        case 'exitsUnseen': exits(); return true;
        case 'teamSwitched':
          switched = true;
          chat.deliver('acp:error', { error: SWITCHED });
          exits();
          return true;
        case 'hide': shown = 'Hidden'; chat.unmount(); return true;
        case 'show':
        case 'showAfterEnd': shown = 'Shown'; chat.mount(); return true;
        case 'close':
          shown = 'Closed';
          session.close();
          chat.unmount();
          return true;
        default: return false;
      }
    },
    observe(instance) {
      switch (instance) {
        case 'program': return shown === 'Closed' && program === 'Running' ? 'LeftRunning' : program;
        case 'chat': return shown;
        case 'turn': return turn();
        case 'question': return question();
        case 'reason':
          return switched && (shown !== 'Shown' || session.messages.some((m) => m.role === 'system' && m.content === SWITCHED)) ? 'Said' : 'Unsaid';
        default: throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
