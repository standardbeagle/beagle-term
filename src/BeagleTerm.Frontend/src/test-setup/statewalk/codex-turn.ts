/** tests/Statewalk/models/window/codex-turn.kdl against the real panel's state (codex-panel.ts). */
import { openCodexPanel, text } from '../codex-panel';
import type { Scenario, ScenarioHost } from './scenarios';

export const fixture = 'a-prompt-codex-works-on';

const STOP_WAIT_MS = 5_000;
const LIMIT = 'ACP error: Internal error';
const MODEL_ERROR = '{"error":{"message":"The model refused the request."}}';
const LATE = 'Words that come too late';

export function start(host: ScenarioHost): Scenario {
  const codex = openCodexPanel(host);
  const { session, kept } = codex;
  codex.created();
  codex.send('Say something');
  let thought = false;
  let late = false;

  const compaction = (status: string) => codex.update({ sessionUpdate: 'compaction_update', compactionId: 'compaction-1', status });
  const compactionLine = () => session.messages.find((m) => m.id === 'compaction:compaction-1')?.content;
  /** Codex settles a compaction before it ends the turn, unlike a call. */
  const settleCompaction = (status: string) => { if (compactionLine()?.startsWith('Compacting')) compaction(status); };
  const callEnds = (status: string) => codex.update({ sessionUpdate: 'tool_call_update', toolCallId: 'call_1', status });
  const cancelled = () => {
    settleCompaction('cancelled');
    codex.endsTurn('stopped');
  };

  const actions: Record<string, () => void> = {
    ends() { codex.endsTurn('completed'); },
    endsWithErrorAsText() {
      codex.update(text('agent_message_chunk', MODEL_ERROR));
      codex.endsTurn('completed');
    },
    fails() {
      settleCompaction('failed');
      codex.endsTurn('failed', LIMIT);
    },
    stop() { codex.stop.stop(); },
    cancelled,
    cancelsItself: cancelled,
    letGo() { host.passTime(STOP_WAIT_MS + 1); },
    writes() { codex.update(text('agent_message_chunk', 'The first half')); },
    calls() { codex.update({ sessionUpdate: 'tool_call', toolCallId: 'call_1', kind: 'execute', title: 'echo hello', status: 'in_progress' }); },
    callEnds() { callEnds('completed'); },
    callFails() { callEnds('failed'); },
    thinks() {
      thought = true;
      codex.update(text('agent_thought_chunk', 'Looking at the folder'));
    },
    compacts() { compaction('in_progress'); },
    compacted() { compaction('completed'); },
    writesLate() {
      late = true;
      codex.update(text('agent_message_chunk', LATE));
    },
    endsLate() { codex.endsTurn('stopped'); }
  };

  const letGo = () => codex.says('the agent did not confirm');

  function turn(): string {
    if (session.isProcessing) return letGo() ? 'Revived' : codex.stop.stopping ? 'Stopping' : 'Running';
    if (letGo()) return 'LetGo';
    if (codex.says(LIMIT)) return 'Failed';
    return session.messages.some((m) => m.interrupted) ? 'Cancelled' : 'Answered';
  }

  function answer(): string {
    const said = codex.afterPrompt.filter((m) => m.role === 'assistant');
    if (said.length > 1) return `${said.length} answers`;
    const [message] = said;
    if (!message) return 'Nothing';
    if (message.content === MODEL_ERROR) return 'AnError';
    if (message.isStreaming) return 'Part';
    if (message.interrupted) return 'CutOff';
    return turn() === 'Cancelled' || letGo() ? 'LooksFinished' : 'Whole';
  }

  function call(): string {
    const row = codex.shownCall;
    if (!row) return 'None';
    if (row.status === 'completed') return 'Done';
    if (row.status === 'failed') return 'Failed';
    // As TurnFold.svelte: a call runs only while the chat works.
    return row.status === 'in_progress' && session.isProcessing ? 'Running' : 'Stopped';
  }

  function compactionState(): string {
    const line = compactionLine();
    if (!line) return 'None';
    if (line.startsWith('Compacting')) return 'Running';
    if (line.includes('cancelled')) return 'Cancelled';
    return line.startsWith('Compaction failed') ? 'Failed' : 'Done';
  }

  return {
    perform(action) {
      actions[action]?.();
      return action in actions;
    },
    observe(instance) {
      switch (instance) {
        case 'turn': return turn();
        case 'answer': return answer();
        case 'call': return call();
        case 'thought': return kept.reasoningContent ? 'Shown' : thought ? 'Gone' : 'None';
        case 'compaction': return compactionState();
        case 'late':
          if (session.messages.some((m) => m.role === 'assistant' && m.content.includes(LATE))) return 'Shown';
          if (letGo() && !session.turnAbandoned) return 'Over';
          return late ? 'Dropped' : 'Nothing';
        default: throw new Error(`no instance '${instance}'`);
      }
    }
  };
}
