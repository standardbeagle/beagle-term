/** tests/Statewalk/models/window/codex-requests.kdl against the real panel's state (codex-panel.ts). */
import { openCodexPanel, text } from '../codex-panel';
import type { Scenario, ScenarioHost } from './scenarios';

export const fixture = 'codex-asks-while-it-works';

export function start(host: ScenarioHost): Scenario {
  const codex = openCodexPanel(host);
  const { session, kept, prompts } = codex;
  codex.created();
  codex.mode('plan');
  codex.send('Plan the painting');
  const asked = new Set<string>();
  /** Codex took the question back. The daemon does not pass that on, so the window cannot know. */
  let withdrawn = false;

  const ask = (requestId: string, request: Record<string, unknown>) => {
    asked.add(requestId);
    codex.asks(requestId, request);
  };
  const askToRun = () => ask('permission', {
    toolCall: { toolCallId: 'call_1', kind: 'execute', title: 'Run command' },
    options: [{ optionId: 'allow_once', name: 'Yes, proceed', kind: 'allow_once' }, { optionId: 'cancel', name: 'No', kind: 'reject_once' }]
  });
  const askQuestion = () => ask('question', {
    kind: 'elicitation',
    elicitation: {
      mode: 'form', message: 'Codex needs your input to continue.',
      requestedSchema: { type: 'object', properties: { colour: { type: 'string', title: 'Which colour?', oneOf: [{ const: 'Blue', title: 'Blue' }] } }, required: ['colour'] }
    }
  });
  const cancelled = () => codex.endsTurn('stopped');

  const actions: Record<string, () => void> = {
    ends() { codex.endsTurn('completed'); },
    cancelsItself: cancelled,
    stop() { codex.stop.stop(); },
    cancelled,
    asksToRun: askToRun,
    asksToRunToo: askToRun,
    allow() { prompts.respondPermission('allow_once'); },
    refuse() { prompts.respondPermission('cancel'); },
    asks: askQuestion,
    asksToo: askQuestion,
    answer() { prompts.answerQuestion('accept', { colour: 'Blue' }); },
    decline() { prompts.answerQuestion('decline'); },
    timesOut() { withdrawn = true; },
    proposes() {
      codex.update(text('agent_message_chunk', '# Paint it blue'));
      ask('plan', {
        toolCall: { toolCallId: 'plan-review:1', kind: 'switch_mode', title: 'Implement this plan?' },
        options: [{ optionId: 'implement_plan', name: 'Yes, implement this plan', kind: 'allow_once' }, { optionId: 'revise_plan', name: 'No', kind: 'reject_once' }]
      });
    },
    carryOut() {
      prompts.respondPermission('implement_plan');
      codex.mode('default');
    },
    keepPlanning() { prompts.respondPermission('revise_plan'); }
  };

  /** Where a request is while the window has not answered it. */
  function open(requestId: string): 'Shown' | 'Behind' | 'Dropped' | 'Lost' {
    if (kept.pendingPermission?.requestId === requestId) return 'Shown';
    if (!session.isProcessing) return 'Dropped';
    if (!kept.pendingPermission) return 'Lost';
    // The other one is on screen. Had this one been dropped, nothing would come up when that is settled, and it would read Lost then.
    return 'Behind';
  }

  return {
    perform(action) {
      actions[action]?.();
      return action in actions;
    },
    observe(instance) {
      if (instance === 'prompt') {
        if (session.isProcessing) return codex.stop.stopping ? 'Stopping' : 'Working';
        return session.messages.some((m) => m.interrupted) ? 'Cancelled' : 'Answered';
      }
      const answer = codex.answerTo(instance);
      switch (instance) {
        case 'permission':
          if (!asked.has(instance)) return 'Unasked';
          if (!answer) return open(instance);
          return answer.optionId === 'allow_once' ? 'Allowed' : 'Refused';
        case 'question': {
          if (!asked.has(instance)) return 'Unasked';
          if (answer) return withdrawn ? 'Unheard' : answer.answer?.action === 'accept' ? 'Answered' : 'Declined';
          const at = open(instance);
          return !withdrawn ? at : at === 'Shown' ? 'Outdated' : at === 'Behind' ? 'OutdatedBehind' : at;
        }
        case 'plan':
          if (!asked.has(instance)) return 'None';
          if (!answer) return open(instance);
          return answer.optionId === 'implement_plan' && codex.shownMode === 'default' ? 'CarriedOut' : 'Kept';
        default:
          throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
