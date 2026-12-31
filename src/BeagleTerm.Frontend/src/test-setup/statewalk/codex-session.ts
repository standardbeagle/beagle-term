/** tests/Statewalk/models/window/codex-session.kdl against the real panel's state (codex-panel.ts). */
import { openCodexPanel, text } from '../codex-panel';
import type { Scenario, ScenarioHost } from './scenarios';

export const fixture = 'a-codex-chat-going-on-with-an-old-conversation';

const NO_SIGN_IN = 'ACP error: Authentication required';

export function start(host: ScenarioHost): Scenario {
  const codex = openCodexPanel(host, 'old-conversation');
  const { session, kept } = codex;
  let asked = 0;

  const actions: Record<string, () => void> = {
    loads() {
      codex.created(true);
      codex.update(text('user_message_chunk', 'What was asked before'));
      codex.update(text('agent_message_chunk', 'What was answered before'));
      codex.mode('default');
      codex.idle();
    },
    startsAnew() {
      codex.created(false);
      codex.mode('default');
    },
    needsSignIn() {
      codex.created(false);
      codex.signedOut();
    },
    fails() { codex.refused('ACP error: Internal error'); },
    exits() { codex.exited(); },
    describes() { codex.update({ sessionUpdate: 'available_commands_update', availableCommands: [{ name: 'plan' }, { name: 'compact' }] }); },
    changes() { codex.mode(codex.shownMode === 'plan' ? 'default' : 'plan'); },
    picked() { codex.mode(codex.shownMode === 'plan' ? 'default' : 'plan'); },
    asksFromNowOn() { codex.approval('read-only'); },
    judgesItself() { codex.approval('agent'); },
    send() { codex.send(`Prompt ${++asked}`); },
    answers() {
      codex.update(text('agent_message_chunk', 'An answer'));
      codex.endsTurn('completed');
    },
    signInLost() {
      codex.endsTurn('failed', NO_SIGN_IN);
      codex.signedOut();
    }
  };

  return {
    perform(action) {
      actions[action]?.();
      return action in actions;
    },
    observe(instance) {
      switch (instance) {
        case 'session':
          if (kept.signedOut) return 'SignedOut';
          if (session.isConnected) return 'Open';
          if (session.status === 'Exited') return 'Exited';
          return codex.says('Internal error') ? 'Refused' : 'Starting';
        case 'history':
          if (codex.says('this is a new one')) return 'LeftBehind';
          return session.messages.some((m) => m.role === 'assistant' && m.content === 'What was answered before') ? 'Shown' : 'Unknown';
        case 'commands':
          return kept.activity.commands.length ? 'Listed' : 'Unknown';
        case 'mode':
          return { default: 'Default', plan: 'Plan' }[codex.shownMode ?? ''] ?? 'Unknown';
        case 'asking':
          if (codex.shownApproval === 'read-only') return kept.skipsQuestions ? 'Asks, and the chat says it may not' : 'Asks';
          return codex.shownApproval === 'agent' ? (kept.skipsQuestions === 'Auto review' ? 'MayNot' : 'Unsaid') : 'Unknown';
        case 'prompt':
          if (!asked) return 'None';
          if (codex.says(NO_SIGN_IN)) return 'Failed';
          return codex.afterPrompt.some((m) => m.role === 'assistant') ? 'Answered' : 'Open';
        case 'work':
          return session.isProcessing ? 'Working' : 'Idle';
        default:
          throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
