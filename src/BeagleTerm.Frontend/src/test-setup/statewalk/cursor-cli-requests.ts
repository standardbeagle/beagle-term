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
/** Cursor's question as a permission: every choice is an "allow once". */
const CHOICES = [
  { optionId: 'blue', name: 'Blue', kind: 'allow_once' },
  { optionId: 'green', name: 'Green', kind: 'allow_once' },
  { optionId: '__ask_question_skip__', name: 'Skip', kind: 'reject_once' }
];
const OUTCOME: Record<string, string> = { 'allow-once': 'Once', 'allow-always': 'Always', 'reject-once': 'Rejected' };
const FIRST = 'ask_1_q0', SECOND = 'ask_1_q1';

export const fixture = 'cursor-cli-asking';

export function start(host: ScenarioHost): Scenario {
  const chat = openAcpChat(host, 'cursor');
  chat.mount();
  chat.created();
  chat.prompt('Tidy up the project');

  /** The requests Cursor waits on, by the daemon's id for them; and the option each was answered with. */
  const waiting = new Set<string>();
  const answers = new Map<string, string>();
  /** The option the user pressed, by the request that was on screen. */
  const pressed = new Map<string, string>();
  const asked = new Set<string>();
  let stopSent = false, over = false, refusedPlan = false, refusedReport = false;

  host.link.sent = (message) => {
    chat.sent.push(message);
    const { type, payload } = message;
    if (type === 'acp:abort') {
      stopSent = true;
      // The daemon answers all Cursor waits for with an error, which Cursor takes as a rejection.
      waiting.clear();
    } else if (type === 'acp:permissionResponse') {
      const id = String(payload.requestId);
      if (!waiting.delete(id)) throw new Error(`the window answered ${id}, which nobody waits for`);
      answers.set(id, String(payload.optionId));
      queueMicrotask(() => chat.deliver('acp:permissionResolved', { requestId: id, optionId: payload.optionId }));
    }
  };

  function ask(id: string, title: string, options: typeof PERMISSION) {
    waiting.add(id);
    asked.add(id);
    chat.asksPermission(id, title, options);
  }

  /** The user presses a button of the question on screen, which has to be the one the model names. */
  function press(id: string, optionId: string) {
    const shown = chat.kept.pendingPermission;
    if (shown?.requestId !== id) throw new Error(`${shown?.requestId ?? 'nothing'} is on screen, not ${id}`);
    if (!shown.options.some((o) => o.optionId === optionId)) throw new Error(`${id} offers no ${optionId}`);
    pressed.set(id, optionId);
    chat.prompts.respondPermission(optionId);
  }

  const onScreen = () => chat.kept.pendingPermission?.requestId ?? null;

  /** Where a request stands that was asked: on screen, behind the one on screen, answered, or gone with its turn. */
  function request(id: string): string {
    if (onScreen() === id) return 'Shown';
    const answer = answers.get(id);
    if (answer) return pressed.get(id) === answer ? 'Answered' : 'Swapped';
    if (over) return 'Withdrawn';
    return onScreen() ? 'Waiting' : 'Lost';
  }

  function permission(id: string): string {
    if (!asked.has(id)) return 'Unasked';
    const is = request(id);
    return is === 'Answered' ? OUTCOME[answers.get(id)!] : is;
  }

  function question(): string {
    const id = asked.has(SECOND) ? SECOND : FIRST;
    if (!asked.has(id)) return 'Unasked';
    const is = request(id);
    if (is === 'Shown' || is === 'Waiting') return `${id === FIRST ? 'First' : 'Second'}${is}`;
    if (is === 'Answered') return id === SECOND ? 'Answered' : over ? 'Withdrawn' : 'Between';
    return is;
  }

  return {
    perform(action, instance) {
      const permissionOf = /^(asksTo|allow|alwaysAllow|reject)(Edit|Fetch)/.exec(action);
      if (permissionOf) {
        const [, act] = permissionOf;
        if (act === 'asksTo') ask(instance, instance === 'edit' ? 'Edit notes.md' : 'Fetch example.org', PERMISSION);
        else press(instance, act === 'allow' ? 'allow-once' : act === 'alwaysAllow' ? 'allow-always' : 'reject-once');
        return true;
      }
      switch (action) {
        case 'asksQuestion':
        case 'asksQuestionToo': ask(FIRST, 'Which colour?', CHOICES); return true;
        case 'asksSecond':
        case 'asksSecondToo': ask(SECOND, 'Which shade?', CHOICES); return true;
        // The second choice: an answer that took the first would show.
        case 'answerFirst': press(FIRST, 'green'); return true;
        case 'answerSecond': press(SECOND, 'green'); return true;
        case 'skipSecond': press(SECOND, '__ask_question_skip__'); return true;
        case 'proposesPlan':
          refusedPlan = true;
          chat.deliver('acp:update', {
            kind: 'plan', update: { entries: [{ content: 'Sort the notes', priority: 'medium', status: 'pending' }] }
          });
          return true;
        case 'reports':
          // The daemon answers Cursor with an error and tells the window nothing.
          refusedReport = true;
          return true;
        case 'stop': chat.stop(); return true;
        case 'ends':
        case 'stopped':
          over = true;
          chat.deliver('acp:idle');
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
        case 'fetch': return permission(instance);
        case 'question': return question();
        case 'plan': return refusedPlan && chat.kept.activity.plan.length === 1 ? 'TakenAsAccepted' : 'Unmade';
        case 'report': return refusedReport ? 'Unheard' : 'Unsent';
        default: throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
