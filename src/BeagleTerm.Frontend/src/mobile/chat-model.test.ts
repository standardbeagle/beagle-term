import { describe, expect, it } from 'vitest';
import {
  applyEvent,
  applyTerminal,
  chatActivity,
  chatsToAnswer,
  chatTitle,
  createChat,
  enqueue,
  groupChats,
  MAX_QUEUE,
  mustQueue,
  parseChatList,
  showSent,
  summaryActivity,
  takeNext,
  toolsSummary,
  type ChatModel
} from './chat-model';

const ev = (method: string, params: Record<string, unknown> = {}) => ({ method, params: { sessionId: 'c1', ...params } });

function attached(busy = false, extra: Record<string, unknown> = {}): ReturnType<typeof ev> {
  return ev('acp.attached', { busy, pendingPermissionIds: [], ...extra });
}

function live(): ChatModel {
  const chat = createChat('c1', 'codex', 0);
  applyEvent(chat, attached());
  return chat;
}

describe('chat-model: the conversation', () => {
  it('streams deltas into one assistant message and closes it on idle', () => {
    const chat = live();
    applyEvent(chat, ev('acp.delta', { content: 'Hel' }));
    applyEvent(chat, ev('acp.delta', { content: 'lo' }));
    expect(chat.items).toHaveLength(1);
    expect(chat.items[0]).toMatchObject({ type: 'assistant', text: 'Hello', streaming: true });
    expect(chat.busy).toBe(true);
    applyEvent(chat, ev('acp.idle'));
    expect(chat.items[0]).toMatchObject({ streaming: false });
    expect(chat.busy).toBe(false);
  });

  it('says where the host could not save a part, and that a message of the user’s is one', () => {
    const chat = live();
    applyEvent(chat, ev('acp.gap', { lost: 3 }));
    applyEvent(chat, ev('acp.gap', { lost: 1, prompt: true }));
    expect(chat.items).toMatchObject([
      { type: 'system', text: expect.stringContaining('missing here') },
      { type: 'system', text: expect.stringContaining('Your message was sent') }
    ]);
  });

  it('collects one turn’s tool calls into one row, merged by id, and a new prompt starts a new row', () => {
    const chat = live();
    applyEvent(chat, ev('acp.update', { kind: 'tool_call', update: { toolCallId: 't1', title: 'Read a.ts', kind: 'read' } }));
    applyEvent(chat, ev('acp.delta', { content: 'Looking' }));
    applyEvent(chat, ev('acp.update', { kind: 'tool_call', update: { toolCallId: 't2', title: 'Run tests', kind: 'execute', status: 'in_progress' } }));
    applyEvent(chat, ev('acp.update', { kind: 'tool_call_update', update: { toolCallId: 't1', status: 'completed' } }));
    const rows = chat.items.filter((i) => i.type === 'tools');
    expect(rows).toHaveLength(1);
    expect(rows[0].type === 'tools' && rows[0].toolIds).toEqual(['t1', 't2']);
    expect(chat.tools.t1.status).toBe('completed');
    const s = toolsSummary(chat, ['t1', 't2']);
    expect(s).toMatchObject({ count: 2, failed: 0 });
    expect(s.running?.title).toBe('Run tests');

    applyEvent(chat, ev('acp.idle'));
    expect(chat.tools.t2.status).toBe('interrupted');
    showSent(chat, { promptId: 'p1', text: 'again' });
    applyEvent(chat, ev('acp.update', { kind: 'tool_call', update: { toolCallId: 't3', title: 'x' } }));
    expect(chat.items.filter((i) => i.type === 'tools')).toHaveLength(2);
  });

  it('says a signed-out agent is signed out, live or replayed, and ends the turn', () => {
    const signedOut = { method: 'acp.signedOut', params: { sessionId: 'c', message: 'agy is signed out.' } };
    for (const replaying of [false, true]) {
      const chat = createChat('c');
      chat.replaying = replaying;
      chat.busy = true;
      applyEvent(chat, signedOut);
      expect(chat.busy).toBe(false);
      expect(chat.items).toEqual([expect.objectContaining({ type: 'system', tone: 'error', text: expect.stringContaining('agy is signed out.') })]);
    }
  });

  it('reads back the same prompt asked twice as two prompts', () => {
    const chat = createChat('c1');
    const asked = ev('acp.update', { kind: 'user_message_chunk', update: { content: { type: 'text', text: 'continue' } } });
    applyEvent(chat, asked);
    applyEvent(chat, ev('acp.delta', { content: 'one' }));
    applyEvent(chat, asked);
    applyEvent(chat, ev('acp.delta', { content: 'two' }));
    expect(chat.items.map((i) => i.type)).toEqual(['user', 'assistant', 'user', 'assistant']);
  });

  it('replaces the plan whole', () => {
    const chat = live();
    applyEvent(chat, ev('acp.update', { kind: 'plan', update: { entries: [{ content: 'a', status: 'completed' }, { content: 'b', status: 'pending' }] } }));
    applyEvent(chat, ev('acp.update', { kind: 'plan', update: { entries: [{ content: 'c', status: 'in_progress' }] } }));
    expect(chat.plan).toEqual([{ content: 'c', priority: undefined, status: 'in_progress' }]);
  });

  it('keeps thinking for the running turn only', () => {
    const chat = live();
    applyEvent(chat, ev('acp.reasoning', { content: 'hmm' }));
    expect(chat.thinking).toBe('hmm');
    applyEvent(chat, ev('acp.idle'));
    expect(chat.thinking).toBe('');
  });

  it('shows a prompt sent from another window once, by its id', () => {
    const chat = live();
    showSent(chat, { promptId: 'p1', text: 'from the phone' });
    applyEvent(chat, ev('acp.prompted', { content: 'from the phone', promptId: 'p1' }));
    applyEvent(chat, ev('acp.prompted', { content: 'from the desk', promptId: 'p2' }));
    expect(chat.items.filter((i) => i.type === 'user').map((i) => 'text' in i && i.text)).toEqual(['from the phone', 'from the desk']);
  });

  it('reads the user’s recorded prompt (user_message_chunk) as history, without repeating one just shown', () => {
    const chat = live();
    showSent(chat, { promptId: 'p1', text: 'hello' });
    applyEvent(chat, ev('acp.update', { kind: 'user_message_chunk', update: { content: { type: 'text', text: 'hello' } } }));
    applyEvent(chat, ev('acp.update', { kind: 'user_message_chunk', update: { content: { type: 'text', text: 'older' } } }));
    expect(chat.items.filter((i) => i.type === 'user')).toHaveLength(2);
  });

  it('ignores what it does not know', () => {
    const chat = live();
    applyEvent(chat, ev('acp.somethingNew', { x: 1 }));
    applyEvent(chat, null);
    applyEvent(chat, ev('acp.update', { kind: 'usage_update', update: {} }));
    expect(chat.items).toHaveLength(0);
    expect(chat.busy).toBe(false);
  });
});

describe('chat-model: questions', () => {
  const request = (id: string) => JSON.stringify({
    requestId: id, toolCall: { title: 'Edit a.ts' }, options: [{ optionId: 'allow', name: 'Allow', kind: 'allow_once' }, { optionId: 'deny', name: 'Deny' }]
  });

  it('shows a live permission request, and puts it away when another window answers it', () => {
    const chat = live();
    applyEvent(chat, ev('acp.permissionRequest', { request: request('r1') }));
    expect(chat.question).toMatchObject({ requestId: 'r1', title: 'Edit a.ts' });
    expect(chat.question?.options.map((o) => o.optionId)).toEqual(['allow', 'deny']);
    applyEvent(chat, ev('acp.permissionResolved', { requestId: 'other' }));
    expect(chat.question).not.toBeNull();
    applyEvent(chat, ev('acp.permissionResolved', { requestId: 'r1', optionId: 'allow' }));
    expect(chat.question).toBeNull();
  });

  it('a replayed request is open only if the attach statement names it', () => {
    const open = createChat('c1', null, 0);
    applyEvent(open, ev('acp.permissionRequest', { request: request('r1') }));
    expect(open.question).toBeNull();
    applyEvent(open, attached(true, { pendingPermissionIds: ['r1'] }));
    expect(open.question?.requestId).toBe('r1');

    const answered = createChat('c1', null, 0);
    applyEvent(answered, ev('acp.permissionRequest', { request: request('r1') }));
    applyEvent(answered, attached(false));
    expect(answered.question).toBeNull();
  });

  it('keeps a second question behind the first until that is settled, live and after a replay', () => {
    const chat = live();
    const replayed = createChat('c1', null, 0);
    for (const c of [chat, replayed]) for (const id of ['r1', 'r2', 'r3']) applyEvent(c, ev('acp.permissionRequest', { request: request(id) }));
    applyEvent(replayed, attached(true, { pendingPermissionIds: ['r1', 'r2', 'r3'] }));
    for (const c of [chat, replayed]) {
      expect(c.question?.requestId).toBe('r1');
      applyEvent(c, ev('acp.permissionResolved', { requestId: 'r2' }));
      expect(c.question?.requestId).toBe('r1');
      applyEvent(c, ev('acp.permissionResolved', { requestId: 'r1' }));
      expect(c.question?.requestId).toBe('r3');
    }
  });

  it('reads the agent’s question (elicitation) on the same path', () => {
    const chat = live();
    applyEvent(chat, ev('acp.permissionRequest', {
      request: JSON.stringify({ requestId: 'q1', kind: 'elicitation', elicitation: { mode: 'form', message: 'Which?', requestedSchema: { type: 'object', properties: { pick: { type: 'string', enum: ['a', 'b'] } } } } })
    }));
    expect(chat.question?.elicitation?.message).toBe('Which?');
    expect(chatActivity(chat, true, 0)).toBe('needs-input');
  });
});

describe('chat-model: lifecycle', () => {
  it('a replayed exit waits for the statement; a recovered chat is ended', () => {
    const chat = createChat('c1', null, 0);
    applyEvent(chat, ev('acp.exited'));
    expect(chat.exited).toBe(false);
    applyEvent(chat, attached(false, { recovered: true }));
    expect(chat).toMatchObject({ exited: true, recovered: true, replaying: false });
    expect(chatActivity(chat, true, 0)).toBe('disconnected');
  });

  it('a live exit and a close end the chat', () => {
    const chat = live();
    applyEvent(chat, ev('acp.exited'));
    expect(chat.exited).toBe(true);
    const closed = live();
    applyEvent(closed, ev('acp.closed'));
    expect(closed).toMatchObject({ exited: true, closed: true });
  });

  it('a busy attach is working; an idle one is ready', () => {
    const busy = createChat('c1', null, 1000);
    applyEvent(busy, attached(true));
    expect(chatActivity(busy, true, 1000)).toBe('working');
    expect(chatActivity(live(), true, 0)).toBe('ready');
  });
});

describe('chat-model: the queue', () => {
  it('queues while a turn runs or a question is open, and gives the next prompt when the agent is free', () => {
    const chat = live();
    expect(mustQueue(chat)).toBe(false);
    applyEvent(chat, ev('acp.turnBegan'));
    expect(mustQueue(chat)).toBe(true);
    expect(enqueue(chat, '  first ')).toBe(true);
    expect(enqueue(chat, 'second')).toBe(true);
    expect(enqueue(chat, '   ')).toBe(false);
    expect(takeNext(chat)).toBeNull();
    applyEvent(chat, ev('acp.idle'));
    expect(takeNext(chat)?.text).toBe('first');
    expect(chat.queue.map((q) => q.text)).toEqual(['second']);
  });

  it('is bounded', () => {
    const chat = live();
    for (let i = 0; i < MAX_QUEUE; i++) expect(enqueue(chat, `p${i}`)).toBe(true);
    expect(enqueue(chat, 'one more')).toBe(false);
  });

  it('never sends into an ended chat or during the replay', () => {
    const replaying = createChat('c1', null, 0);
    enqueue(replaying, 'x');
    expect(takeNext(replaying)).toBeNull();
    const ended = live();
    enqueue(ended, 'x');
    applyEvent(ended, ev('acp.exited'));
    expect(takeNext(ended)).toBeNull();
  });
});

describe('chat-model: the list', () => {
  const raw = {
    chats: [
      { chatId: 'a', agent: 'codex', busy: true, waiting: 0, place: { project: 'web', projectKey: 'origin:web', folder: 'web', branch: 'main' } },
      { chatId: 'b', agent: 'agy', waiting: 1, place: { project: 'web', projectKey: 'origin:web' } },
      { chatId: 'c', agent: 'opencode', exited: true, recovered: true },
      { agent: 'nobody' },
      'junk'
    ]
  };

  it('reads chat:list defensively', () => {
    const list = parseChatList(raw, 'host:wsl');
    expect(list.map((c) => c.chatId)).toEqual(['a', 'b', 'c']);
    expect(list[0]).toMatchObject({ via: 'host:wsl', busy: true, place: { branch: 'main' } });
    expect(parseChatList(null, null)).toEqual([]);
  });

  it('rings and groups: the one waiting on the user first, chats in no project last', () => {
    const list = parseChatList(raw, null);
    expect(list.map(summaryActivity)).toEqual(['working', 'needs-input', 'disconnected']);
    const groups = groupChats(list);
    expect(groups.map((g) => g.name)).toEqual(['web', 'Other chats']);
    expect(groups[0].chats.map((c) => c.chatId)).toEqual(['b', 'a']);
    expect(chatTitle(list[0])).toBe('Codex · web');
    expect(chatTitle(list[2])).toBe('opencode');
  });
});

describe('an agent that waits on a card', () => {
  it('rings in the list, and the dock counts only what is answered in the chat: the Inbox counts the card', () => {
    const count = (...chats: object[]) => chatsToAnswer(parseChatList({ chats: chats.map((c, i) => ({ chatId: `c${i}`, ...c })) }, null));
    expect(summaryActivity(parseChatList({ chats: [{ chatId: 'c', waiting: 1, waitsOnCard: true }] }, null)[0])).toBe('needs-input');
    expect(count({ waiting: 1, waitsOnCard: true })).toBe(0);
    expect(count({ waiting: 1 })).toBe(1);
    expect(count({ waiting: 2, waitsOnCard: true }, { waiting: 1, exited: true })).toBe(1);
  });

  it('needs the user while it waits, whether the phone was there when it began or not', () => {
    const chat = createChat('c1', 'codex', 0);
    applyEvent(chat, attached(true, { waitingOn: 'Push it?' }));
    expect(chatActivity(chat, true, 0)).toBe('needs-input');
    applyEvent(chat, ev('acp.waitingOn', { waitingOn: null }));
    expect(chatActivity(chat, true, 0)).toBe('working');
    applyEvent(chat, ev('acp.waitingOn', { waitingOn: 'Push it?' }));
    expect([chat.waitingOn, chatActivity(chat, true, 0)]).toEqual(['Push it?', 'needs-input']);
  });
});

describe('chat-model: the commands the agent runs as terminals', () => {
  const start = ev('acp.terminal', { terminalId: 't1', state: 'running', command: 'npm test' });

  it('shows one where it started, as work that is never idle or stalled, until it ends', () => {
    const chat = live();
    applyEvent(chat, start, 0);
    expect(chat.items).toEqual([expect.objectContaining({ type: 'terminal', terminalId: 't1' })]);
    expect(chatActivity(chat, true, 10 * 60_000)).toBe('working');
    applyEvent(chat, ev('acp.terminal', { terminalId: 't1', state: 'exited', exitCode: 2, screen: 'boom' }));
    expect(chat.terminals.t1).toMatchObject({ state: 'exited', exitCode: 2, screen: 'boom', command: 'npm test' });
    expect(chat.items).toHaveLength(1);
    expect(chatActivity(chat, true, 10 * 60_000)).toBe('ready');
  });

  it('an exit is final: neither a replayed start nor a read that was on its way revives it', () => {
    const chat = live();
    applyEvent(chat, start);
    applyEvent(chat, ev('acp.terminal', { terminalId: 't1', state: 'exited', exitCode: 0, screen: 'done' }));
    applyEvent(chat, start);
    applyTerminal(chat, { terminalId: 't1', state: 'running', screen: 'old' });
    expect(chat.terminals.t1).toMatchObject({ state: 'exited', screen: 'done' });
  });

  it('the statement says which are open now; one it does not list ended unseen, and a gone agent has none', () => {
    const chat = createChat('c1');
    applyEvent(chat, start);
    applyEvent(chat, ev('acp.terminal', { terminalId: 't2', state: 'running' }));
    applyEvent(chat, attached(true, { terminals: [{ terminalId: 't2', state: 'running' }] }));
    expect([chat.terminals.t1.state, chat.terminals.t2.state]).toEqual(['exited', 'running']);

    const gone = createChat('c1');
    applyEvent(gone, start);
    applyEvent(gone, attached(false, { recovered: true }));
    expect(gone.terminals.t1.state).toBe('exited');
  });
});
