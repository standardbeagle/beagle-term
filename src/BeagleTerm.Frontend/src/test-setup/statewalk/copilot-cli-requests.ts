/** tests/Statewalk/models/window/copilot-cli-requests.kdl against the window's own chat (statewalk-copilot-chat.ts). */
import { openCopilotChat } from '../statewalk-copilot-chat';
import type { Scenario, ScenarioHost } from './scenarios';

const STOP_CONFIRM_MS = 5_000;
const PLACES = ['Shown', 'Next', 'Last'];

export const fixture = 'a-copilot-turn-that-asks';

export function start(host: ScenarioHost): Scenario {
  const { kept, prompts, copilot, sent, session, ask, stop } = openCopilotChat(host);
  copilot.opens();
  ask('ask me');
  let turn = 'Running';
  const asked = new Set<string>();
  /** What Copilot asked and nothing settled, the oldest first. */
  let open: string[] = [];
  const settle = (id: string) => { open = open.filter((o) => o !== id); };

  const answers = (id: string) => sent.filter((m) => m.type === 'acp:permissionResponse' && m.payload.requestId === id).map((m) => m.payload);

  function request(id: string): string {
    if (!asked.has(id)) return 'NotAsked';
    const shown = kept.pendingPermission?.requestId;
    const place = open.indexOf(id);
    if (place < 0) {
      if (shown === id) return turn === 'GivenUp' ? 'Shown' : 'Stale';
      const [answer] = answers(id);
      return answer && !answer.cancelled ? 'Answered' : 'Over';
    }
    // Only the one on screen can be seen; the others come up in the order they were asked in.
    if (shown !== open[0]) return 'Dropped';
    return PLACES[place];
  }

  /** The user's answer to what is on screen: it must be the one the model names. */
  function answer(id: string, yes: boolean) {
    if (kept.pendingPermission?.requestId !== id) throw new Error(`${id} is not on screen`);
    if (kept.pendingPermission.elicitation) prompts.answerQuestion(yes ? 'accept' : 'decline', yes ? { choice: 'x' } : undefined);
    else prompts.respondPermission(yes ? 'allow_once' : 'reject_once');
    if (answers(id).length !== 1) throw new Error(`${answers(id).length} answers to ${id}`);
    settle(id);
  }

  return {
    perform(action, instance) {
      switch (action) {
        case 'asked':
        case 'askedBeside':
        case 'askedThird':
          asked.add(instance);
          open.push(instance);
          copilot.asks(instance, instance === 'question');
          return true;
        case 'askedLate':
          asked.add(instance);
          copilot.asks(instance, instance === 'question');
          if (kept.pendingPermission === null && answers(instance)[0]?.cancelled !== true) throw new Error('it was not answered cancelled');
          return true;
        case 'accept': answer(instance, true); return true;
        case 'refuse': answer(instance, false); return true;
        case 'endedByAgent':
        case 'nextEndedByAgent':
        case 'lastEndedByAgent': settle(instance); copilot.settles(instance); return true;
        case 'stops': turn = 'Cancelling'; stop(); return true;
        case 'waitsTooLong':
          host.passTime(STOP_CONFIRM_MS + 1);
          turn = session.turnAbandoned ? 'GivenUp' : 'still waited for';
          open = [];
          return true;
        case 'ends':
          copilot.ends(turn === 'Running' ? 'completed' : 'stopped');
          turn = session.isProcessing ? 'still shown as running' : 'Over';
          open = [];
          return true;
        default: return false;
      }
    },
    observe: (instance) => (instance === 'turn' ? turn : request(instance))
  };
}
