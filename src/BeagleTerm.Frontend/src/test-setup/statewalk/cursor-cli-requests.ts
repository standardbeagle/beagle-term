/**
 * tests/Statewalk/models/window/cursor-cli-requests.kdl against the real prompts, stream and session link. This plays Cursor CLI and
 * the session daemon between it and the window.
 */
import { openAcpChat } from '../acp-chat-window';
import type { Scenario, ScenarioHost } from './scenarios';

const PERMISSION = [
  { optionId: 'allow-once', name: 'Allow once', kind: 'allow_once' },
  { optionId: 'allow-always', name: 'Allow always', kind: 'allow_always' },
  { optionId: 'reject-once', name: 'Reject', kind: 'reject_once' }
];
/** What the daemon makes of cursor/ask_question (AcpCursorRequests): one form, whose second question takes several answers. */
const FORM = {
  mode: 'form', message: 'About the colours',
  requestedSchema: { type: 'object', properties: {
    q0: { type: 'string', title: 'Which colour?', oneOf: [{ const: 'blue', title: 'Blue' }, { const: 'green', title: 'Green' }] },
    q1: { type: 'array', title: 'Which rooms?', items: { type: 'string', oneOf: [{ const: 'hall', title: 'Hall' }, { const: 'attic', title: 'Attic' }] } }
  } }
};
const FILLED_IN = { q0: 'green', q1: ['hall', 'attic'] };
/** And of cursor/create_plan: the plan's text in the chat, and this card. */
const PLAN_TEXT = 'Sort the notes, then the pictures';
const PLAN = [
  { optionId: 'accept', name: 'Accept plan', kind: 'allow_once' },
  { optionId: 'reject', name: 'Reject plan', kind: 'reject_once' }
];
const OUTCOME: Record<string, string> = {
  'allow-once': 'Once', 'allow-always': 'Always', 'reject-once': 'Rejected', accept: 'Accepted', reject: 'Rejected', answered: 'Answered', declined: 'Skipped'
};

export const fixture = 'cursor-cli-asking';

export function start(host: ScenarioHost): Scenario {
  const chat = openAcpChat(host, 'cursor');
  chat.mount();
  chat.created();
  chat.prompt('Tidy up the project');

  /** The requests Cursor waits on, by the daemon's id for them; and what each was answered with. */
  const waiting = new Set<string>();
  const answers = new Map<string, string>();
  /** What the user did, by the request that was on screen. */
  const pressed = new Map<string, string>();
  const asked = new Set<string>();
  let stopSent = false, over = false, refusedReport = false;

  host.link.sent = (message) => {
    chat.sent.push(message);
    const { type, payload } = message;
    if (type === 'acp:abort') {
      stopSent = true;
      // The daemon answers all Cursor waits for: a permission with an error, which Cursor takes as a rejection, the rest `cancelled`.
      waiting.clear();
    } else if (type === 'acp:permissionResponse') {
      const id = String(payload.requestId);
      if (!waiting.delete(id)) throw new Error(`the window answered ${id}, which nobody waits for`);
      answers.set(id, heard(payload));
      queueMicrotask(() => chat.deliver('acp:permissionResolved', { requestId: id, optionId: payload.optionId }));
    }
  };

  /** The answer as Cursor gets it. A form that lost one of its answers on the way is no answer. */
  function heard({ optionId, answer }: { optionId?: unknown; answer?: { action: string; content?: unknown } }): string {
    if (!answer) return String(optionId);
    if (answer.action === 'decline') return 'declined';
    return JSON.stringify(answer.content) === JSON.stringify(FILLED_IN) ? 'answered' : `answered ${JSON.stringify(answer)}`;
  }

  function ask(id: string, request: Record<string, unknown>) {
    waiting.add(id);
    asked.add(id);
    chat.deliver('acp:permissionRequest', { request: JSON.stringify({ requestId: id, ...request }) });
  }

  /** The question on screen, which has to be the one the model names. */
  function shown(id: string) {
    const up = chat.kept.pendingPermission;
    if (up?.requestId !== id) throw new Error(`${up?.requestId ?? 'nothing'} is on screen, not ${id}`);
    return up;
  }
  function press(id: string, optionId: string) {
    if (!shown(id).options.some((o) => o.optionId === optionId)) throw new Error(`${id} offers no ${optionId}`);
    pressed.set(id, optionId);
    chat.prompts.respondPermission(optionId);
  }
  function fillIn(action: 'accept' | 'decline') {
    if (shown('question').elicitation?.message !== FORM.message) throw new Error('the questions are not on screen as a form');
    pressed.set('question', action === 'accept' ? 'answered' : 'declined');
    chat.prompts.answerQuestion(action, action === 'accept' ? FILLED_IN : undefined);
  }

  const onScreen = () => chat.kept.pendingPermission?.requestId ?? null;

  /** Where a request stands: not asked, on screen, behind the one on screen, answered, or gone with its turn. */
  function request(id: string): string {
    if (!asked.has(id)) return 'Unasked';
    if (onScreen() === id) return 'Shown';
    const answer = answers.get(id);
    if (answer) return pressed.get(id) === answer ? OUTCOME[answer] : 'Swapped';
    if (over) return 'Withdrawn';
    return onScreen() ? 'Waiting' : 'Lost';
  }

  return {
    perform(action, instance) {
      const permissionOf = /^(asksTo|allow|alwaysAllow|reject)(Edit|Fetch)/.exec(action);
      if (permissionOf) {
        const [, act] = permissionOf;
        if (act === 'asksTo') ask(instance, { options: PERMISSION, toolCall: { title: instance === 'edit' ? 'Edit notes.md' : 'Fetch example.org' } });
        else press(instance, act === 'allow' ? 'allow-once' : act === 'alwaysAllow' ? 'allow-always' : 'reject-once');
        return true;
      }
      switch (action) {
        case 'asksQuestion':
        case 'asksQuestionToo':
          ask('question', { kind: 'elicitation', options: [], toolCall: { title: FORM.message }, elicitation: FORM });
          return true;
        case 'answer': fillIn('accept'); return true;
        case 'skip': fillIn('decline'); return true;
        case 'proposesPlan':
        case 'proposesPlanToo':
          chat.deliver('acp:delta', { content: `\n\n${PLAN_TEXT}\n\n`, segKey: '1:0' });
          ask('plan', { options: PLAN, toolCall: { title: 'Carry out the plan “Tidy”?', kind: 'switch_mode' } });
          return true;
        case 'acceptPlan': press('plan', 'accept'); return true;
        case 'rejectPlan': press('plan', 'reject'); return true;
        case 'reports':
          // The daemon answers Cursor with an error and tells the window nothing.
          refusedReport = true;
          return true;
        case 'stop': chat.stop(); return true;
        case 'ends':
        case 'stopped':
          over = true;
          chat.idle();
          return true;
        default: return false;
      }
    },
    observe(instance) {
      switch (instance) {
        case 'turn':
          if (!chat.session.isProcessing) return 'Over';
          return stopSent ? 'Stopping' : 'Running';
        case 'edit':
        case 'fetch':
        case 'question': return request(instance);
        case 'plan': {
          const is = request('plan');
          // The user is asked about what they can read.
          return is === 'Unasked' || chat.session.messages.some((m) => m.role === 'assistant' && m.content.includes(PLAN_TEXT)) ? is : `${is}, and the plan is not in the chat`;
        }
        case 'report': return refusedReport ? 'Unheard' : 'Unsent';
        default: throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
