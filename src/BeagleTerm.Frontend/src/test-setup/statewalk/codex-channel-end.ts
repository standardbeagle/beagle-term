/**
 * tests/Statewalk/models/window/codex-channel-end.kdl against the real panel's state (codex-panel.ts). Whether Codex itself runs is
 * the scenario's to know: the adapter does not tell BeagleTerm, so nothing in the window shows it.
 */
import { openCodexPanel, text } from '../codex-panel';
import type { Scenario, ScenarioHost } from './scenarios';

export const fixture = 'a-codex-chat-in-a-turn';

const KILLED = 'ACP error: The Codex app-server was killed by SIGKILL, which usually means it ran out of memory. '
  + 'The agent starts it again on the next request.';
const GONE = 'The agent process is no longer running.';

export function start(host: ScenarioHost): Scenario {
  const codex = openCodexPanel(host);
  const { session, kept, prompts } = codex;
  codex.created();
  codex.send('Run echo hello');
  let codexRuns = true;
  let asked = false;

  const actions: Record<string, () => void> = {
    dies() {
      if (session.isProcessing) codex.endsTurn('failed', GONE);
      codex.exited();
    },
    crashes() {
      codexRuns = false;
      codex.endsTurn('failed', KILLED);
    },
    crashesUnseen() { codexRuns = false; },
    answers() {
      codex.update(text('agent_message_chunk', 'It printed hello.'));
      codex.endsTurn('completed');
    },
    sendNext() {
      codexRuns = true;
      codex.send('Are you there?');
    },
    asks() {
      asked = true;
      codex.asks('request', {
        toolCall: { toolCallId: 'call_1', kind: 'execute', title: 'Run command' },
        options: [{ optionId: 'allow_once', name: 'Yes, proceed', kind: 'allow_once' }]
      });
    },
    allow() { prompts.respondPermission('allow_once'); }
  };

  return {
    perform(action) {
      actions[action]?.();
      return action in actions;
    },
    observe(instance) {
      const gone = !session.isConnected && session.status === 'Exited';
      switch (instance) {
        case 'adapter':
          return gone ? 'Gone' : 'Runs';
        case 'codex':
          return gone ? 'Gone' : codexRuns ? 'Runs' : 'Down';
        case 'prompt': {
          if (session.isProcessing) return codexRuns && !gone ? 'Open' : 'Stuck';
          if (codex.afterPrompt.some((m) => m.role === 'assistant')) return 'Answered';
          return codex.afterPrompt.some((m) => m.role === 'system' && m.content === KILLED) ? 'Failed' : 'Unanswered';
        }
        case 'request':
          if (!asked) return 'None';
          if (codex.answerTo('request')) return 'Settled';
          return kept.pendingPermission?.requestId === 'request' ? 'Shown' : 'Dropped';
        default:
          throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
