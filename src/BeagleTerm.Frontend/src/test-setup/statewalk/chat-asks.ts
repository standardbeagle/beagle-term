/** tests/Statewalk/models/window/chat-asks.kdl against an `/acp` chat's own state (opencode-chat.ts). */
import { openOpencodeChat, type OpencodeChat } from '../opencode-chat';
import type { Scenario, ScenarioHost } from './scenarios';

export const fixture = 'two-requests-at-once';

export function start(host: ScenarioHost): Scenario {
  /** What the host keeps of the chat: every message about it, in order. */
  const record: [string, Record<string, unknown>][] = [];
  const open: string[] = [];
  const asked = new Set<string>();
  const here = new Set<string>();
  let reloaded = false;
  let over = false;

  let chat: OpencodeChat = openOpencodeChat(host);
  chat.created();
  chat.ask('Do both');

  const tell = (type: string, payload: Record<string, unknown>) => { record.push([type, payload]); chat.hear(type, payload); };
  function ask(id: string) {
    asked.add(id);
    open.push(id);
    tell('acp:permissionRequest', { request: JSON.stringify({
      requestId: id, options: [{ optionId: 'once', kind: 'allow_once', name: 'Allow once' }],
      toolCall: { toolCallId: `call-${id}`, title: `Run ${id}`, kind: 'execute' }
    }) });
  }
  const settled = (id: string, more: Record<string, unknown>) => {
    open.splice(open.indexOf(id), 1);
    tell('acp:permissionResolved', { requestId: id, ...more });
  };
  function answer(id: string) {
    chat.prompts.respondPermission('once');
    // Only what reached the host counts, under the id it was sent with.
    if (!chat.answerTo(id)) return;
    here.add(id);
    settled(id, { optionId: 'once' });
  }

  const actions: Record<string, () => void> = {
    asks: () => ask('first'),
    asksToo: () => ask('second'),
    asksAfter: () => ask('second'),
    answer: () => answer('first'),
    answerSecond: () => answer('second'),
    answeredElsewhere: () => settled('first', { optionId: 'once' }),
    secondElsewhere: () => settled('second', { optionId: 'once' }),
    ends() { over = true; chat.ends('completed'); },
    reload() {
      reloaded = true;
      const { sessionId, turns } = chat;
      chat.leave?.();
      chat = openOpencodeChat(host, { attach: { sessionId, turns } });
      chat.created({ reattached: true });
      for (const [type, payload] of record) chat.hear(type, payload);
      chat.hear('acp:attached', { correlationId: chat.sentLast('acp:attach')!.correlationId, busy: true, pendingPermissionIds: [...open], turnState: turns.now() });
    }
  };

  return {
    perform(action) { actions[action]?.(); return action in actions; },
    observe(instance) {
      if (instance === 'turn') return chat.session.isProcessing ? 'Working' : 'Over';
      if (instance === 'window') return reloaded ? 'Reloaded' : 'Open';
      if (!asked.has(instance)) return 'Unasked';
      if (chat.kept.pendingPermission?.requestId === instance) return 'Shown';
      if (!open.includes(instance)) return here.has(instance) ? 'Answered' : 'Elsewhere';
      if (over) return 'Dropped';
      return chat.kept.openAsks > 1 ? 'Behind' : 'Lost';
    }
  };
}
