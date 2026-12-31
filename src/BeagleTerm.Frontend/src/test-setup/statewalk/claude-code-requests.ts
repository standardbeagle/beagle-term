/**
 * tests/Statewalk/models/window/claude-code-requests.kdl against the parts of a /claude chat. This plays Claude, which asks for a
 * file and then a question, and another window, which answers what this one keeps behind an older request.
 */
import { answerTo, begins, claudeResult, claudeSays, interruptedNotice, stoppedResult, toolRequest, toolResult, whenReady } from '../claude-chat-parts';
import type { Scenario, ScenarioHost } from './scenarios';

export const fixture = 'a-claude-turn-that-asks';

const TOOLS: Record<string, { name: string; input: object }> = {
  first: { name: 'Write', input: { file_path: '/x', content: 'y' } },
  second: { name: 'AskUserQuestion', input: { questions: [{ question: 'Which?', header: 'Which', options: [{ label: 'One' }, { label: 'Two' }] }] } }
};

export function start(host: ScenarioHost): Scenario {
  const ready = whenReady(host, (chat) => { chat.sends('a prompt'); chat.says(begins()); });
  /** What Claude knows of its requests. */
  const claude: Record<string, 'NotAsked' | 'Open' | 'Answered' | 'Withdrawn' | 'Settled'> = { first: 'NotAsked', second: 'NotAsked' };
  let turn = 'Working';
  let other = false;

  function answer(id: string, allowed: boolean) {
    const chat = ready();
    if (chat.shown() === id) {
      if (id === 'first') chat.parts.prompts.sendPermissionResponse({ allow: allowed });
      else chat.parts.prompts.sendQuestionResponse(allowed ? { q0: 'One' } : null);
      const [told] = chat.answersTo(id);
      if (told?.response.response.behavior !== (allowed ? 'allow' : 'deny')) throw new Error(`Claude was told ${JSON.stringify(told)}`);
    }
    // Else another window answers it. This one hears nothing until the tool has its result.
    claude[id] = 'Answered';
  }

  /** The chat shows the oldest request it holds. The second is behind the first while Claude waits for both. */
  const isShown = (id: string) => ready().shown() === id;
  const isBehind = (id: string) => id === 'second' && claude.first === 'Open' && isShown('first');

  return {
    perform(action, instance) {
      const chat = ready();
      const denied = chat.answersTo(instance).some((r) => r.response.response.behavior === 'deny');
      switch (action) {
        case 'asks': {
          const { name, input } = TOOLS[instance];
          claude[instance] = 'Open';
          chat.says(claudeSays('m1', { type: 'tool_use', id: `call-${instance}`, name, input }), toolRequest(instance, name, input));
          return true;
        }
        case 'allow': answer(instance, true); return true;
        case 'deny': answer(instance, false); return true;
        case 'withdraws': claude[instance] = 'Withdrawn'; chat.says({ type: 'control_cancel_request', request_id: instance }); return true;
        case 'returns':
          chat.says(toolResult(`call-${instance}`, denied || claude[instance] === 'Withdrawn'));
          claude[instance] = 'Settled';
          return true;
        case 'asksOther':
          other = true;
          chat.says({ type: 'control_request', request_id: 'other', request: { subtype: 'elicitation', mcp_server_name: 'a server', message: 'Sign in' } });
          return true;
        case 'stop': turn = 'Stopping'; chat.parts.link.interruptTurn(); return true;
        case 'confirms': turn = 'Stopped'; chat.says(answerTo(chat.asked('interrupt').at(-1)!, { still_queued: [] })); return true;
        case 'ends':
          if (turn === 'Stopped') chat.says(interruptedNotice(), stoppedResult());
          else chat.says(claudeResult());
          turn = 'Ended';
          return true;
        default: return false;
      }
    },
    observe(instance) {
      const chat = ready();
      if (instance === 'other') {
        if (!other) return 'None';
        return chat.answersTo('other').some((r) => r.response.subtype === 'error') ? 'Refused' : 'Waiting';
      }
      if (instance === 'turn') return chat.session.isProcessing === (turn !== 'Ended') ? turn : `${turn}, and the chat says otherwise`;
      const state = claude[instance];
      if (state === 'Open') return isShown(instance) || isBehind(instance) ? 'Open' : 'open, and the chat does not hold it';
      if (state === 'Withdrawn' || state === 'Settled') return isShown(instance) ? 'LeftOpen' : state;
      return state;
    }
  };
}
