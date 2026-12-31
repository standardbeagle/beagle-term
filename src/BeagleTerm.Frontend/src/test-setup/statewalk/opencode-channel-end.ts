/** tests/Statewalk/models/window/opencode-channel-end.kdl against the window's own chat; this plays the session server. */
import { openOpencodeChat } from '../opencode-chat';
import type { Scenario, ScenarioHost } from './scenarios';

const ASK = 'the-approval';

export const fixture = 'an-opencode-chat-asking-for-an-approval';

export function start(host: ScenarioHost): Scenario {
  let chat = openOpencodeChat(host);
  chat.created();
  chat.ask('the prompt');
  chat.asksFor(ASK, 'echo one');

  /** What the host knows, whether or not a window is there. */
  let program: 'Working' | 'Idle' | 'Gone' = 'Working';
  let answered = false;
  let away = false;

  /** The host's answer to `acp:attach`: the chat so far, then what is true now. */
  function playBack() {
    away = false;
    chat.created();
    chat.asksFor(ASK, 'echo one');
    const gone = program === 'Gone';
    chat.hear('acp:attached', {
      ...(gone ? { exited: true } : { busy: program === 'Working' }),
      turnState: chat.turns.now(),
      pendingPermissionIds: answered || gone ? [] : [ASK]
    });
  }

  return {
    perform(action) {
      switch (action) {
        case 'allow':
          chat.prompts.respondPermission('once');
          answered = !!chat.answerTo(ASK);
          return true;
        case 'allowOnPhone': answered = true; return true;
        case 'endsTurn': program = 'Idle'; chat.ends('completed'); return true;
        case 'endsTurnUnseen': program = 'Idle'; chat.turns.end(); return true;
        // The host also ends the lost prompt (`acp:error`, `acp:idle`), before or after this: the exit alone must do.
        case 'exits': program = 'Gone'; chat.hear('acp:exited'); return true;
        case 'exitsUnseen': program = 'Gone'; return true;
        case 'reload':
          away = true;
          chat.leave();
          chat = openOpencodeChat(host, { attach: chat });
          return true;
        case 'attachedAsking':
        case 'attachedToTheDead':
        case 'attachedAnswered': playBack(); return true;
        default: return false;
      }
    },
    observe(instance) {
      const { session, kept } = chat;
      switch (instance) {
        case 'program':
          if (away) return program;
          return !session.isConnected ? 'Gone' : session.isProcessing ? 'Working' : 'Idle';
        case 'window': return session.sessionId ? 'Here' : chat.sentLast('acp:attach') ? 'Away' : 'asked for nothing';
        case 'ask':
          if (away) return answered ? 'AnsweredUnseen' : 'Unseen';
          if (kept.pendingPermission) return answered ? 'AskedAgain' : 'Shown';
          return answered ? 'Answered' : program === 'Gone' ? 'TakenDown' : 'gone from the screen';
        default: throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
