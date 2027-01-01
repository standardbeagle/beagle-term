// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL chat; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(
    resolve(dirname(packagePath), pkg.module)
  );
});

import { mount, unmount, tick } from 'svelte';

const { handlers, mockSend, toasts } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  toasts: [] as string[][]
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  getConnectionStatus: () => 'connected',
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
vi.mock('$lib/stores/notifications.svelte', () => ({
  notificationStore: { showToast: (...args: string[]) => toasts.push(args), record: () => ({}) }
}));

// No xterm in unit tests (AGENTS.md): an agent terminal's block attaches one.
vi.mock('./InlinePtyTerminal.svelte', () => ({ default: () => {} }));

import AcpChat from './AcpChat.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { agentTurns } from '$lib/stores/agent-turns.svelte';
import { createAiChatSession, chatActivityState, type AiChatSession } from '$lib/stores/ai-chat.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function mountChat(session: AiChatSession, props: Record<string, unknown> = {}) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(AcpChat as never, {
    target: host,
    props: { session, sessionManagerId: 'sm-1', ...props }
  }) as Record<string, unknown>;
  return host;
}

async function destroy() {
  if (mounted) { await unmount(mounted); mounted = null; }
}

function deliver(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

function sent(type: string): Record<string, any>[] {
  return mockSend.mock.calls.filter((c) => c[0] === type).map((c) => c[1]);
}

async function settle() {
  await tick();
  await Promise.resolve();
  await tick();
}

function openSession(): AiChatSession {
  const session = createAiChatSession();
  session.open({});
  return session;
}

afterEach(async () => {
  await destroy();
  host?.remove();
  host = null;
  handlers.clear();
  mockSend.mockReset();
  toasts.length = 0;
});

/** Creates, and answers the create: a live chat bound to `sessionId`. */
async function liveChat(sessionId = 'acp-1', props: Record<string, unknown> = {}) {
  const session = openSession();
  const el = mountChat(session, props);
  await settle();
  deliver('acp:created', { sessionId, correlationId: sent('acp:create')[0].correlationId });
  await settle();
  return { session, el };
}

function button(el: HTMLElement, text: string): HTMLButtonElement | undefined {
  return [...el.querySelectorAll('button')].find((b) => b.textContent?.trim() === text) as HTMLButtonElement | undefined;
}

describe('AcpChat permission prompt', () => {
  async function prompted() {
    const chat = await liveChat('acp-1');
    deliver('acp:permissionRequest', {
      sessionId: 'acp-1',
      request: JSON.stringify({ requestId: 'req-1', toolCall: { title: 'Run rm' }, options: [{ optionId: 'allow', name: 'Allow' }] })
    });
    await settle();
    return chat;
  }

  it('puts the question back when its answer was not delivered', async () => {
    const { el, session } = await prompted();
    button(el, 'Allow')!.click();
    await settle();
    expect(sent('acp:permissionResponse')[0]).toMatchObject({ requestId: 'req-1', optionId: 'allow' });
    expect(el.querySelector('.acp-permission')).toBeNull();

    deliver('acp:error', { sessionId: 'acp-1', requestId: 'req-1', error: 'The permission answer was not delivered: bridge down' });
    await settle();

    // Back, saying why, still answerable — and the chat knows it is blocked on the user.
    expect(el.querySelector('.acp-permission')).not.toBeNull();
    expect(el.querySelector('[data-testid="acp-permission-failure"]')?.textContent).toContain('bridge down');
    expect(button(el, 'Allow')).toBeTruthy();
    expect(session.blockedOnUser).toBe(true);
  });

  const asks = (requestId: string, title: string) => deliver('acp:permissionRequest', {
    sessionId: 'acp-1',
    request: JSON.stringify({ requestId, toolCall: { title }, options: [{ optionId: 'allow', name: 'Allow' }] })
  });
  const refusesFirst = () => deliver('acp:error', { sessionId: 'acp-1', requestId: 'req-1', error: 'no longer waiting for an answer' });

  it('does not put back a question another window answered first', async () => {
    const { el } = await prompted();
    button(el, 'Allow')!.click();
    await settle();

    deliver('acp:permissionResolved', { sessionId: 'acp-1', requestId: 'req-1', optionId: 'allow' });
    refusesFirst();
    await settle();

    expect(el.querySelector('.acp-permission')).toBeNull();
  });

  it('a question asked beside another waits for it, and each answer goes to its own', async () => {
    const { el, session } = await prompted();
    asks('req-2', 'Run the tests');
    await settle();
    expect(el.querySelector('.acp-permission')?.textContent).toContain('Run rm');
    button(el, 'Allow')!.click();
    await settle();
    expect(el.querySelector('.acp-permission')?.textContent).toContain('Run the tests');
    expect(session.blockedOnUser).toBe(true);
    button(el, 'Allow')!.click();
    await settle();
    expect(sent('acp:permissionResponse').map((p) => p.requestId)).toEqual(['req-1', 'req-2']);
    expect(el.querySelector('.acp-permission')).toBeNull();
    // The first answer did not arrive: it comes back, though another was answered since.
    refusesFirst();
    await settle();
    expect(el.querySelector('.acp-permission')?.textContent).toContain('Run rm');
  });

  it('a press on its way when the question went elsewhere does not answer the one behind it', async () => {
    const { el } = await prompted();
    asks('req-2', 'Run the tests');
    await settle();
    deliver('acp:permissionResolved', { sessionId: 'acp-1', requestId: 'req-1', optionId: 'allow' });
    await settle();
    button(el, 'Allow')!.click();
    await settle();
    expect(sent('acp:permissionResponse')).toEqual([]);
    expect(el.querySelector('.acp-permission')?.textContent).toContain('Run the tests');
  });

  it('a refused answer never covers the question asked since', async () => {
    const { el, session } = await prompted();
    button(el, 'Allow')!.click();
    await settle();
    asks('req-2', 'Run the tests');
    await settle();

    refusesFirst();
    await settle();

    expect(el.querySelector('.acp-permission')?.textContent).toContain('Run the tests');
    expect(session.blockedOnUser).toBe(true);
    button(el, 'Allow')!.click();
    await settle();
    expect(sent('acp:permissionResponse').at(-1)).toMatchObject({ requestId: 'req-2' });
  });

  it('a permission prompt whose computer is away is not answered and not kept for later: it says so, and is answered again once it is back', async () => {
    let state = 'disconnected';
    const manager = vi.spyOn(sessionManagerStore, 'getSessionManager').mockImplementation(() => ({ id: 'sm-1', connectionKey: 'u@box:22', state }) as never);
    const { el, session } = await prompted();
    button(el, 'Allow')!.click();
    await settle();
    expect(sent('acp:permissionResponse')).toEqual([]);
    expect(mockSend.mock.calls.some(([type]) => String(type).startsWith('delivery:'))).toBe(false);
    expect(el.querySelector('[data-testid="acp-permission-failure"]')?.textContent?.trim()).toMatch(/^Not sent: .*box.* is away/);
    expect(session.blockedOnUser).toBe(true);

    state = 'connected';
    button(el, 'Allow')!.click();
    await settle();
    expect(sent('acp:permissionResponse')).toHaveLength(1);
    manager.mockRestore();
  });

  it.each([
    ['a permission', { options: [{ optionId: 'allow', name: 'Allow' }] }, '.acp-option-btn'],
    ['a question', { kind: 'elicitation', options: [], elicitation: { mode: 'form', message: 'Go on?', requestedSchema: { type: 'object', properties: {} } } }, '[data-testid="acp-question-submit"]']
  ])('gives the keyboard back to the message box after %s is answered', async (_what, extra, answer) => {
    const { el } = await liveChat('acp-1');
    deliver('acp:permissionRequest', { sessionId: 'acp-1', request: JSON.stringify({ requestId: 'back-1', toolCall: { title: 'Run rm' }, ...extra }) });
    await settle();
    const button = el.querySelector<HTMLButtonElement>(answer)!;
    button.focus();
    button.click();
    await settle();
    expect(el.querySelector('.acp-permission')).toBeNull();
    // The turn goes on, and this agent has no queue: the box is closed, and the chat holds the keyboard for it.
    expect(document.activeElement).toBe(el.querySelector('.ai-chat'));
    deliver('acp:idle', { sessionId: 'acp-1' });
    await settle();
    expect(document.activeElement).toBe(el.querySelector('.input-area textarea'));
  });

  it("shows the agent's question as a form and sends the answer on the permission path", async () => {
    const { el, session } = await liveChat('acp-1');
    deliver('acp:permissionRequest', {
      sessionId: 'acp-1',
      request: JSON.stringify({
        requestId: 'q-1', kind: 'elicitation', options: [], toolCall: { title: 'Codex needs your input to continue.' },
        elicitation: {
          mode: 'form', message: 'Codex needs your input to continue.',
          requestedSchema: { type: 'object', properties: { color: { type: 'string', title: 'Which color?', oneOf: [{ const: 'Red', title: 'Red' }, { const: 'Blue', title: 'Blue' }] } }, required: ['color'] }
        }
      })
    });
    await settle();

    expect(el.querySelector('[data-testid="acp-question"]')).not.toBeNull();
    expect(session.blockedOnUser).toBe(true);
    const blue = [...el.querySelectorAll<HTMLInputElement>('input[type="radio"]')].find((r) => r.value === 'Blue')!;
    blue.checked = true;
    blue.dispatchEvent(new Event('change', { bubbles: true }));
    await settle();
    el.querySelector<HTMLButtonElement>('[data-testid="acp-question-submit"]')!.click();
    await settle();

    expect(sent('acp:permissionResponse')[0]).toEqual({
      sessionId: 'acp-1', requestId: 'q-1', answer: { action: 'accept', content: { color: 'Blue' } }
    });
    expect(el.querySelector('[data-testid="acp-question"]')).toBeNull();
  });

  it('a restored prompt can be dismissed without sending anything', async () => {
    const { el, session } = await prompted();
    button(el, 'Allow')!.click();
    await settle();
    deliver('acp:error', { sessionId: 'acp-1', requestId: 'req-1', error: 'no longer waiting' });
    await settle();
    mockSend.mockClear();

    (el.querySelector('[data-testid="acp-permission-dismiss"]') as HTMLButtonElement).click();
    await settle();

    expect(el.querySelector('.acp-permission')).toBeNull();
    expect(session.blockedOnUser).toBe(false);
    expect(sent('acp:permissionResponse')).toEqual([]);
  });

  it('an error about some other request does not resurrect the prompt', async () => {
    const { el } = await prompted();
    button(el, 'Allow')!.click();
    await settle();
    deliver('acp:error', { sessionId: 'acp-1', requestId: 'req-OTHER', error: 'x' });
    await settle();
    expect(el.querySelector('.acp-permission')).toBeNull();
  });
});

describe('the keyboard of an /acp chat', () => {
  const box = (el: HTMLElement) => el.querySelector<HTMLTextAreaElement>('.input-area textarea')!;
  const permission = () => deliver('acp:permissionRequest', {
    sessionId: 'acp-1', request: JSON.stringify({ requestId: 'req-1', toolCall: { title: 'Run' }, options: [{ optionId: 'allow', name: 'Allow' }] })
  });
  const question = () => deliver('acp:permissionRequest', {
    sessionId: 'acp-1',
    request: JSON.stringify({
      requestId: 'req-1', kind: 'elicitation', options: [], toolCall: { title: 'Which one?' },
      elicitation: { mode: 'form', message: 'Which one?', requestedSchema: { type: 'object', properties: { a: { type: 'string', title: 'Name' } } } }
    })
  });

  /** A chat as today's host opens it: what is written during a turn waits there, so the box stays open. */
  async function queuing() {
    const el = mountChat(openSession());
    await settle();
    deliver('acp:created', { sessionId: 'acp-1', correlationId: sent('acp:create')[0].correlationId, queues: true });
    await settle();
    return { el };
  }

  it.each([['an approval', permission, 'Allow'], ['a question', question, 'Answer']])('is not taken by %s, and is in the message box after the answer', async (_what, ask, word) => {
    const { el } = await queuing();
    box(el).focus();
    ask();
    await settle();
    expect(document.activeElement).toBe(box(el));
    const answer = button(el, word)!;
    answer.focus();
    answer.click();
    await settle();
    expect(el.querySelector('.acp-permission')).toBeNull();
    expect(document.activeElement).toBe(box(el));
  });

  it('is in the message box after an answer, also when it was nowhere before', async () => {
    const { el } = await queuing();
    permission();
    await settle();
    expect(document.activeElement).toBe(document.body);
    const answer = button(el, 'Allow')!;
    answer.focus();
    answer.click();
    await settle();
    expect(document.activeElement).toBe(box(el));
  });
});

describe('AcpChat after a reload', () => {
  const yesterday = Date.UTC(2026, 11, 30, 9, 0, 0);

  it('keeps the times of its messages and counts from when it began', async () => {
    const session = openSession();
    mountChat(session, { attachSessionId: 'acp-1' });
    await settle();
    const correlationId = sent('acp:attach')[0].correlationId;
    deliver('acp:created', { sessionId: 'acp-1', correlationId });
    deliver('acp:update', { sessionId: 'acp-1', kind: 'user_message_chunk', update: { sessionUpdate: 'user_message_chunk', content: { type: 'text', text: 'hello' } }, entry: { id: 'e1', at: new Date(yesterday).toISOString() } });
    deliver('acp:turnBegan', { sessionId: 'acp-1', entry: { id: 'e1b', at: new Date(yesterday).toISOString() } });
    deliver('acp:delta', { sessionId: 'acp-1', content: 'hi there', entry: { id: 'e2', at: new Date(yesterday + 60_000).toISOString() } });
    deliver('acp:idle', { sessionId: 'acp-1', entry: { id: 'e3', at: new Date(yesterday + 90_000).toISOString() } });
    deliver('acp:attached', { sessionId: 'acp-1', correlationId, busy: false, ageMs: 7_200_000 });
    await settle();
    expect(session.messages.map((m) => [m.content, m.timestamp?.getTime()])).toEqual([['hello', yesterday], ['hi there', yesterday + 60_000]]);
    expect(Math.round((Date.now() - session.stats.startedAt) / 1000)).toBe(7200);
    expect(session.stats.workingMs()).toBe(90_000);
  });

  it('counts the time it waited for an answer as such, and a turn that goes on by the clock of its host', async () => {
    const session = openSession();
    mountChat(session, { attachSessionId: 'acp-1' });
    await settle();
    const correlationId = sent('acp:attach')[0].correlationId;
    const at = (ms: number) => ({ id: `e${ms}`, at: new Date(yesterday + ms).toISOString() });
    const request = (requestId: string) => JSON.stringify({ requestId, options: [], toolCall: { title: 'Run it' } });
    deliver('acp:created', { sessionId: 'acp-1', correlationId });
    deliver('acp:turnBegan', { sessionId: 'acp-1', entry: at(0) });
    deliver('acp:permissionRequest', { sessionId: 'acp-1', request: request('p1'), entry: at(10_000) });
    deliver('acp:permissionResolved', { sessionId: 'acp-1', requestId: 'p1', entry: at(70_000) });
    deliver('acp:idle', { sessionId: 'acp-1', entry: at(75_000) });
    deliver('acp:turnBegan', { sessionId: 'acp-1', entry: at(80_000) });
    // The host's clock is far behind this window's.
    deliver('acp:attached', { sessionId: 'acp-1', correlationId, busy: true, ageMs: 90_000, now: new Date(yesterday + 90_000).toISOString() });
    await settle();
    expect(session.stats.blockedMs()).toBe(60_000);
    expect(Math.round(session.stats.workingMs() / 1000)).toBe(25);
  });
});

describe('AcpChat Stop', () => {
  async function working() {
    agentTurns.reset();
    const chat = await liveChat('acp-1');
    deliver('acp:turnBegan', { sessionId: 'acp-1', turnState: { stateVersion: 1, turnOrdinal: 1, completedOrdinal: 0, uncertain: false, errorReported: false } });
    deliver('acp:delta', { sessionId: 'acp-1', content: 'thinking hard' });
    await settle();
    expect(chat.session.isProcessing).toBe(true);
    return chat;
  }

  it('is not at work again when the failed turn is told after the agent exited', async () => {
    const { session } = await working();
    deliver('acp:exited', { sessionId: 'acp-1' });
    await settle();
    deliver('acp:error', { sessionId: 'acp-1', error: 'The agent process is no longer running.' });
    await settle();
    expect(session.isProcessing).toBe(false);
  });

  const stopButton = (el: HTMLElement) => el.querySelector('[data-testid="chat-stop"]') as HTMLButtonElement | null;
  const lastMessage = (s: AiChatSession) => s.messages[s.messages.length - 1];

  it('asks the agent to abort, and the agent\'s idle is the confirmation', async () => {
    vi.useFakeTimers();
    try {
      const { session, el } = await working();
      stopButton(el)!.click();
      await settle();
      expect(sent('acp:abort')[0]).toMatchObject({ sessionId: 'acp-1', correlationId: expect.any(String) });
      expect(stopButton(el)!.textContent).toContain('Stopping');

      deliver('acp:idle', { sessionId: 'acp-1' });
      await settle();
      vi.advanceTimersByTime(10_000);
      await settle();

      expect(session.isProcessing).toBe(false);
      expect(session.messages.some((m) => m.content.includes('did not confirm'))).toBe(false);
      expect(stopButton(el)).toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });

  it('settles the turn locally when the agent never confirms, and ignores what it sends late', async () => {
    vi.useFakeTimers();
    try {
      const { session, el } = await working();
      stopButton(el)!.click();
      await settle();

      vi.advanceTimersByTime(5_001);
      await settle();

      expect(session.isProcessing).toBe(false);
      expect(lastMessage(session).role).toBe('system');
      expect(lastMessage(session).content).toContain('did not confirm');
      expect(stopButton(el)).toBeNull();

      // The stopped turn's late output does not bring the chat back to "working".
      const count = session.messages.length;
      deliver('acp:delta', { sessionId: 'acp-1', content: ' and more' });
      deliver('acp:toolStart', { sessionId: 'acp-1', toolName: 'bash', args: '{}' });
      await settle();
      expect(session.isProcessing).toBe(false);
      expect(session.messages.length).toBe(count);

      // A permission it asks for is released, not shown.
      deliver('acp:permissionRequest', {
        sessionId: 'acp-1', request: JSON.stringify({ requestId: 'late-1', options: [{ optionId: 'allow' }] })
      });
      await settle();
      expect(el.querySelector('.acp-permission')).toBeNull();
      expect(sent('acp:permissionResponse')).toContainEqual({ sessionId: 'acp-1', requestId: 'late-1', cancelled: true });

      // The next prompt is a new turn: its output is live again.
      session.inputValue = 'next';
      el.querySelector('textarea')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
      await settle();
      deliver('acp:delta', { sessionId: 'acp-1', content: 'fresh' });
      await settle();
      expect(session.isProcessing).toBe(true);
      expect(lastMessage(session).content).toBe('fresh');
    } finally {
      vi.useRealTimers();
    }
  });

  it('a second click stops waiting at once', async () => {
    const { session, el } = await working();
    stopButton(el)!.click();
    await settle();
    stopButton(el)!.click();
    await settle();
    expect(session.isProcessing).toBe(false);
    expect(lastMessage(session).content).toContain('did not confirm');
  });
});

describe('AcpChat compaction and turn usage', () => {
  it('writes one line per compaction, started and then settled', async () => {
    const { session } = await liveChat('acp-1');
    deliver('acp:update', { sessionId: 'acp-1', kind: 'compaction_update', update: { compactionId: 'c1', status: 'in_progress' } });
    await settle();
    deliver('acp:update', { sessionId: 'acp-1', kind: 'compaction_summary_chunk', update: { compactionId: 'c1', content: { type: 'text', text: 'secret summary' } } });
    deliver('acp:update', { sessionId: 'acp-1', kind: 'compaction_update', update: { compactionId: 'c1', status: 'completed' } });
    await settle();

    const lines = session.messages.filter((m) => m.id === 'compaction:c1');
    expect(lines).toHaveLength(1);
    expect(lines[0].content).toMatch(/^Conversation compacted/);
    expect(session.messages.some((m) => m.content.includes('secret summary'))).toBe(false);
  });

  it("adds a turn's token counts to the stats", async () => {
    const { session } = await liveChat('acp-1');
    deliver('acp:update', { sessionId: 'acp-1', kind: '_turn_usage', update: { inputTokens: 100, outputTokens: 20, cachedReadTokens: 50 } });
    await settle();
    expect(session.stats.inputTokens).toBe(100);
    expect(session.stats.outputTokens).toBe(20);
    expect(session.stats.cacheReadTokens).toBe(50);
  });

  it('offers Compact only when the agent advertises /compact, and sends it', async () => {
    const { el, session } = await liveChat('acp-1');
    expect(el.querySelector('[data-testid="chat-compact"]')).toBeNull();
    deliver('acp:update', {
      sessionId: 'acp-1', kind: 'available_commands_update',
      update: { availableCommands: [{ name: 'compact', description: 'Compact the conversation' }] }
    });
    await settle();
    const button = el.querySelector<HTMLButtonElement>('[data-testid="chat-compact"]');
    expect(button).not.toBeNull();
    session.inputValue = 'half a thou';
    await settle();
    button!.click();
    await settle();
    expect(sent('acp:input').at(-1)).toMatchObject({ sessionId: 'acp-1', content: '/compact' });
    // What was being typed is still there.
    expect(session.inputValue).toBe('half a thou');
    expect(session.messages.at(-1)?.content).toBe('/compact');
  });
});

/** The daemon's work fold (design §4.6): this chat renders what it is sent and reduces nothing itself. */
describe('AcpChat turn work fold', () => {
  function fold(state: string, rows: Record<string, unknown>[], extra: Record<string, unknown> = {}) {
    return {
      ordinal: 1, state, startedAt: 0, endedAt: state === 'running' ? null : 41_000,
      elapsedMs: 41_000,
      counts: { tools: rows.length, edits: 0, commands: rows.length, commandsFailed: rows.filter((r) => r.status === 'failed').length,
        reads: 0, searches: 0, fetches: 0, other: 0, failed: rows.filter((r) => r.status === 'failed').length },
      latest: rows.length ? { id: rows[rows.length - 1].id, kind: 'execute', title: rows[rows.length - 1].title, status: rows[rows.length - 1].status } : null,
      rows, rowsOmitted: 0, segments: [], anchorSegment: 0, hasFold: true, awaitingUser: false,
      ...extra
    };
  }
  const row = (id: string, title: string, status: string, folded: boolean) =>
    ({ id, kind: 'execute', title, status, afterSeg: 1, folded, ms: 1000 });

  it('a running turn shows its latest call; the settled one folds into counts and opens on click', async () => {
    const { el } = await liveChat('acp-1');
    deliver('acp:delta', { sessionId: 'acp-1', content: 'Looking.', segKey: '1:0' });
    deliver('acp:turnFold', { sessionId: 'acp-1', fold: fold('running', [row('t1', 'npm test', 'in_progress', false)], {
      segments: [{ key: '1:0', index: 0, folded: true }] }) });
    await settle();
    expect(el.querySelector('[data-testid="turn-fold-latest"]')?.textContent).toContain('npm test');

    deliver('acp:delta', { sessionId: 'acp-1', content: 'All green.', segKey: '1:1' });
    deliver('acp:turnFold', { sessionId: 'acp-1', fold: fold('completed', [row('t1', 'npm test', 'completed', true)], {
      segments: [{ key: '1:0', index: 0, folded: true }, { key: '1:1', index: 1, folded: false }] }) });
    deliver('acp:idle', { sessionId: 'acp-1' });
    await settle();

    const toggle = el.querySelector('[data-testid="turn-fold-toggle"]') as HTMLButtonElement;
    expect(toggle.textContent).toContain('Ran 1 command');
    expect(toggle.textContent).toContain('41s');
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    // The short narration is inside the fold; the answer is in front.
    expect(el.textContent).not.toContain('Looking.');
    expect(el.textContent).toContain('All green.');

    toggle.click();
    await settle();
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    expect(el.querySelector('[data-testid="turn-fold-body"]')?.textContent).toContain('Looking.');
    expect(el.querySelectorAll('[data-testid="turn-fold-row"]').length).toBe(1);
  });

  it('a failed call is never folded: the line turns red and the row stays under it', async () => {
    const { el } = await liveChat('acp-1');
    deliver('acp:turnFold', { sessionId: 'acp-1', fold: fold('completed', [
      row('t1', 'npm test', 'failed', false), row('t2', 'ls', 'completed', true)]) });
    await settle();
    const foldEl = el.querySelector('[data-testid="turn-fold"]')!;
    expect(foldEl.classList.contains('failed')).toBe(true);
    const rows = [...el.querySelectorAll('[data-testid="turn-fold-row"]')];
    expect(rows.map((r) => r.textContent)).toEqual([expect.stringContaining('npm test')]);
  });

  it('is rebuilt from the record that another window has replayed, with its question still up', async () => {
    const { session, el } = await liveChat('acp-1');
    const said = () => session.messages.filter((m) => m.role === 'assistant').map((m) => m.content);
    const update = (text: string) => deliver('acp:delta', { sessionId: 'acp-1', content: text });
    const ask = () => deliver('acp:permissionRequest', { sessionId: 'acp-1',
      request: JSON.stringify({ requestId: 'r1', options: [], toolCall: { title: 'Write a.txt', kind: 'edit' } }) });
    update('Hello');
    ask();
    await settle();
    expect(said()).toEqual(['Hello']);

    deliver('acp:created', { sessionId: 'acp-1', correlationId: 'the-other-window' });
    update('Hello');
    ask();
    deliver('acp:attached', { sessionId: 'acp-1', correlationId: 'the-other-window', busy: true, pendingPermissionIds: ['r1'] });
    await settle();
    expect(said()).toEqual(['Hello']);
    expect(el.textContent).toContain('Write a.txt');
  });

  it('a running fold replayed before acp:attached is history; the attach states the current one', async () => {
    const session = openSession();
    const el = mountChat(session, { attachSessionId: 'acp-r' });
    await settle();
    deliver('acp:created', { sessionId: 'acp-r', correlationId: sent('acp:attach')[0].correlationId });
    deliver('acp:turnFold', { sessionId: 'acp-r', fold: fold('running', [row('old', 'stale call', 'in_progress', false)]) });
    await settle();
    expect(el.querySelector('[data-testid="turn-fold"]')).toBeNull();

    deliver('acp:attached', { sessionId: 'acp-r', busy: true,
      turnFold: fold('running', [row('now', 'current call', 'in_progress', false)]) });
    await settle();
    expect(el.querySelector('[data-testid="turn-fold-latest"]')?.textContent).toContain('current call');
  });

  it('a chat opened again after its agent ended says so and offers to go on', async () => {
    const onRestart = vi.fn();
    const el = mountChat(openSession(), { attachSessionId: 'acp-over', command: 'opencode', cwd: '/src', onRestart });
    await settle();
    deliver('acp:created', { sessionId: 'acp-over', correlationId: sent('acp:attach')[0].correlationId });
    deliver('acp:attached', { sessionId: 'acp-over', exited: true, recovered: false, command: 'opencode', cwd: '/src' });
    await settle();

    expect(el.textContent).toContain('This agent ended.');
    expect(el.textContent).not.toContain('background service restarted');
    const restart = el.querySelector<HTMLButtonElement>('[data-testid="restart-recovered"]')!;
    expect(restart.textContent?.trim()).toBe('Start over');
    restart.click();
    await settle();
    expect(onRestart).toHaveBeenCalledWith(expect.objectContaining({ command: 'opencode', cwd: '/src' }));
  });

  // An agent's command runs as a real terminal in the chat (ACP client terminals), under the call that ran it.
  const block = (el: HTMLElement) => el.querySelector<HTMLElement>('[data-testid="acp-terminal"]');
  const runs = (id: string, status: string, folded: boolean, ...terminals: string[]) => ({ ...row(id, 'node ticker', status, folded), terminals });

  it("shows the agent's terminal in its call, and not an id the agent made up", async () => {
    const { el } = await liveChat('acp-1');
    deliver('acp:terminal', { sessionId: 'acp-1', terminalId: 'p1', state: 'running', command: 'node ticker' });
    deliver('acp:turnFold', { sessionId: 'acp-1', fold: fold('running', [runs('t1', 'in_progress', false, 'p1', 'exec-123')]) });
    await settle();
    expect(el.querySelectorAll('[data-testid="acp-terminal"]')).toHaveLength(1);
    expect(block(el)!.dataset.state).toBe('running');
  });

  it('a command still running keeps its call in front after the turn ends, and folds away once it ends', async () => {
    const { el, session } = await liveChat('acp-1');
    deliver('acp:terminal', { sessionId: 'acp-1', terminalId: 'p1', state: 'running', command: 'node ticker' });
    deliver('acp:turnFold', { sessionId: 'acp-1', fold: fold('completed', [runs('t1', 'completed', true, 'p1')]) });
    deliver('acp:idle', { sessionId: 'acp-1' });
    await settle();
    expect(block(el)!.dataset.state).toBe('running');
    expect(session.backgroundWork).toBe(1);

    deliver('acp:terminal', { sessionId: 'acp-1', terminalId: 'p1', state: 'exited', exitCode: 0, screen: 'tick 9' });
    await settle();
    expect(block(el)).toBeNull();
    expect(el.querySelector('[data-testid="turn-fold-row"]')).toBeNull();

    // Its last screen is still there to read: open the work, then the call.
    (el.querySelector('[data-testid="turn-fold-toggle"]') as HTMLButtonElement).click();
    await settle();
    (el.querySelector('.row-toggle') as HTMLButtonElement).click();
    await settle();
    expect(block(el)!.dataset.state).toBe('exited');
    expect(block(el)!.textContent).toContain('exit 0');
  });

  it('a stopped turn says so, with what it had done', async () => {
    const { el } = await liveChat('acp-1');
    deliver('acp:turnFold', { sessionId: 'acp-1', fold: fold('stopped', [row('t1', 'build', 'interrupted', true)], {
      elapsedMs: 130_000 }) });
    await settle();
    const text = el.querySelector('[data-testid="turn-fold-toggle"]')?.textContent ?? '';
    expect(text).toContain('You stopped after 2m 10s');
    expect(text).toContain('Ran 1 command');
  });
});

describe('AcpChat queued prompt', () => {
  it('refused after the user typed on: goes back above what was typed since', async () => {
    const { el, session } = await liveChat();
    deliver('acp:queue', { sessionId: 'acp-1', queue: { items: [] } });
    session.isProcessing = true;
    session.inputValue = 'also check the tests';
    await settle();
    el.querySelector('textarea')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
    await settle();
    const [asked] = sent('acp:queue');
    expect(asked).toMatchObject({ op: 'add', text: 'also check the tests' });
    expect(session.inputValue).toBe('');

    session.inputValue = 'and then';
    deliver('acp:queue:error', { correlationId: asked.correlationId, error: 'The queue is full.' });
    await settle();
    await settle();
    expect(session.inputValue).toBe('also check the tests\n\nand then');
  });

  const words = (el: HTMLElement) => el.textContent!.split('from the queue').length - 1;

  it('is shown once, whether the queue names it first or it went out before the attach', async () => {
    const { el } = await liveChat();
    // The queue's own notice, then the prompt as the agent was handed it.
    deliver('acp:queue', { sessionId: 'acp-1', queue: { items: [] }, sent: { id: 'q1', text: 'from the queue', state: 'sending' } });
    deliver('acp:prompted', { sessionId: 'acp-1', content: 'from the queue', promptId: null, queuedId: 'q1' });
    await settle();
    expect(words(el)).toBe(1);
    // The notice was left to acp:attached, which only tells how the queue stands: the prompt itself still comes.
    deliver('acp:prompted', { sessionId: 'acp-1', content: 'from the queue', promptId: null, queuedId: 'q2' });
    await settle();
    expect(words(el)).toBe(2);
    // This chat's own prompt carries neither id: it is already there.
    deliver('acp:prompted', { sessionId: 'acp-1', content: 'from the queue', promptId: null, queuedId: null });
    await settle();
    expect(words(el)).toBe(2);
  });
});

describe('AcpChat agent exit', () => {
  it('an exit keeps the record (the journal reports the kept transcript); Close is what forgets', async () => {
    const { session } = await liveChat('acp-x');
    mockSend.mockClear();

    deliver('acp:exited', { sessionId: 'acp-x' });
    await settle();
    expect(sent('desktop:forgetAttachment')).toEqual([]);

    session.close();
    await destroy();
    await settle();
    expect(sent('acp:close')[0]).toMatchObject({ sessionId: 'acp-x' });
  });

  const offer = (el: HTMLElement) => el.querySelector<HTMLButtonElement>('[data-testid="restart-recovered"]');

  it('says why and offers to start over at once, and keeps what was typed', async () => {
    const onRestart = vi.fn();
    const { session, el } = await liveChat('acp-x', { command: 'opencode', onRestart });
    session.inputValue = 'not sent yet';
    deliver('acp:exited', { sessionId: 'acp-x', exitCode: 3, command: 'opencode', cwd: '/src' });
    await settle();

    expect(el.querySelector('[data-testid="recovered-transcript"]')?.textContent).toContain('This agent ended with exit code 3.');
    expect(offer(el)?.textContent?.trim()).toBe('Start over');
    expect(el.querySelector<HTMLTextAreaElement>('.input-area textarea')!.value).toBe('not sent yet');
    offer(el)!.click();
    expect(onRestart).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ command: 'opencode', cwd: '/src' }));
  });

  it('still offers it after a desktop switch', async () => {
    const { session } = await liveChat('acp-x', { onRestart: vi.fn() });
    deliver('acp:exited', { sessionId: 'acp-x', exitCode: null });
    await settle();
    await destroy();
    const el = mountChat(session, { onRestart: vi.fn() });
    await settle();
    expect(el.textContent).toContain('This agent ended.');
    expect(offer(el)?.textContent?.trim()).toBe('Start over');
  });

  it('offers nothing for an agent that its stopping server took along', async () => {
    const { session, el } = await liveChat('acp-x', { onRestart: vi.fn() });
    deliver('acp:exited', { sessionId: 'acp-x', exitCode: 143, serverStopping: true });
    await settle();
    expect(session.status).toBe('Exited');
    expect(offer(el)).toBeNull();
  });

  it('offers nothing for an agent that ended before it had started', async () => {
    const session = openSession();
    const el = mountChat(session, { onRestart: vi.fn() });
    await settle();
    deliver('acp:exited', { sessionId: 'acp-x', correlationId: sent('acp:create')[0].correlationId, exitCode: 1 });
    await settle();
    expect(el.textContent).toContain('exited before it finished starting');
    expect(offer(el)).toBeNull();
  });
});

describe('AcpChat taken off the desktop as dead', () => {
  it('ends nothing on its host', async () => {
    const { session } = await liveChat('acp-x');
    deliver('acp:exited', { sessionId: 'acp-x' });
    await settle();
    expect(session.agentMayRun).toBe(false);
    session.keepOnHost = true;
    session.close();
    await destroy();
    await settle();
    expect(sent('acp:close')).toEqual([]);
  });

  it('is not dead while another window has its agent', async () => {
    const { session } = await liveChat('acp-x');
    deliver('acp:displaced', { sessionId: 'acp-x' });
    await settle();
    expect([session.isConnected, session.agentMayRun]).toEqual([false, true]);
  });
});

describe('AcpChat closed while starting', () => {
  it('says so when the create then goes silent, instead of leaking the agent quietly', async () => {
    vi.useFakeTimers();
    try {
      const session = openSession();
      mountChat(session);
      await settle();
      expect(sent('acp:create')).toHaveLength(1);

      session.close();
      await destroy();
      vi.advanceTimersByTime(61_000);
      await settle();

      expect(toasts.map((t) => t[0])).toContain('Could not confirm the agent was stopped');
    } finally {
      vi.useRealTimers();
    }
  });

  it('closes the agent its create turns into, and forgets nothing until that close is answered', async () => {
    const session = openSession();
    mountChat(session);
    await settle();
    const { correlationId } = sent('acp:create')[0];

    session.close();
    await destroy();
    deliver('acp:created', { sessionId: 'late-acp', correlationId });
    await settle();

    const close = sent('acp:close')[0];
    expect(close).toMatchObject({ sessionId: 'late-acp', correlationId: expect.any(String) });
    expect(sent('desktop:forgetAttachment')).toEqual([]);
  });
});

/**
 * The start is the session's, not the mount's (agent-chat-lifecycle). A chat unmounted and
 * remounted while its create was out (a desktop switch) used to send the create again — and the
 * host started a second agent that nothing would ever bind or close.
 */
describe('AcpChat remounted while starting', () => {
  it('waits for its own create instead of sending a second one', async () => {
    const session = openSession();
    mountChat(session);
    await settle();
    const { correlationId } = sent('acp:create')[0];

    await destroy();
    mountChat(session);
    await settle();
    expect(sent('acp:create')).toHaveLength(1);

    deliver('acp:created', { sessionId: 'acp-1', correlationId });
    await settle();
    expect(session.sessionId).toBe('acp-1');
  });

  /**
   * The answer to the create may arrive while NO chat is mounted (a tab or desktop switch in the
   * second a create takes). The handler that would have bound it went with the component, and
   * the agent ran on its host — never recorded on the desktop, never bound — while the remount
   * waited for an answer that had already gone past, and its silence offered a Retry that started
   * a second agent. The same gap /claude had; the lifecycle hands such a create to the store.
   */
  it('a create answered while the chat is unmounted is recorded at once, and the remount binds it', async () => {
    vi.useFakeTimers();
    try {
      const session = openSession();
      const props = { desktopId: 'desk-1', ownerProcessId: 'owner-1', command: 'opencode' };
      mountChat(session, props);
      await settle();
      const { correlationId } = sent('acp:create')[0];

      await destroy();
      deliver('acp:created', { sessionId: 'acp-1', correlationId });
      await settle();

      // Recorded on the desktop now, under the chat slot's own owner — a reload restores it even
      // if this chat is never shown again — and running: an incidental unmount ends nothing.
      expect(sent('desktop:recordAttachment')).toEqual([
        expect.objectContaining({ desktopId: 'desk-1', id: 'acp-1', kind: 'acp', ownerProcessId: 'owner-1' })
      ]);
      expect(sent('acp:close')).toEqual([]);

      const el = mountChat(session, props);
      await settle();

      // Bound to the agent that was started — not a second one.
      expect(sent('acp:create')).toHaveLength(1);
      expect(session.sessionId).toBe('acp-1');
      expect(session.isConnected).toBe(true);
      expect(session.pendingStart).toBeNull();

      session.inputValue = 'hello';
      el.querySelector('textarea')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
      await settle();
      expect(sent('acp:input')).toEqual([expect.objectContaining({ sessionId: 'acp-1', content: 'hello' })]);

      // No create silence fires against a chat that is up.
      vi.advanceTimersByTime(120_000);
      await settle();
      expect(el.querySelector('[data-testid="reattach-failure"]')).toBeNull();
      expect(sent('acp:create')).toHaveLength(1);
    } finally {
      vi.useRealTimers();
    }
  });

  it('a retried attach binds on the retry\'s created, never the abandoned attempt\'s', async () => {
    vi.useFakeTimers();
    try {
      const session = openSession();
      const el = mountChat(session, { attachSessionId: 'acp-old' });
      await settle();
      const first = sent('acp:attach')[0].correlationId;
      vi.advanceTimersByTime(20_000);
      await settle();
      button(el, 'Retry')!.click();
      await settle();
      const second = sent('acp:attach')[1].correlationId;
      expect(second).not.toBe(first);

      deliver('acp:created', { sessionId: 'acp-old', correlationId: first });
      await settle();
      expect(session.sessionId).toBeNull();
      deliver('acp:created', { sessionId: 'acp-old', correlationId: second });
      await settle();
      expect(session.sessionId).toBe('acp-old');
    } finally {
      vi.useRealTimers();
    }
  });

  it('the late refusal of an attach that Retry replaced is not the retry\'s answer, before it or after', async () => {
    vi.useFakeTimers();
    try {
      const session = openSession();
      const el = mountChat(session, { attachSessionId: 'acp-old' });
      await settle();
      const first = sent('acp:attach')[0].correlationId;
      vi.advanceTimersByTime(20_000);
      await settle();
      button(el, 'Retry')!.click();
      await settle();
      const second = sent('acp:attach')[1].correlationId;
      const lateRefusal = { sessionId: 'acp-old', correlationId: first, error: 'Could not reattach to the agent session' };

      deliver('acp:error', lateRefusal);
      await settle();
      expect(session.messages).toEqual([]);
      expect(session.pendingStart).toMatchObject({ kind: 'attach', correlationId: second });

      deliver('acp:created', { sessionId: 'acp-old', correlationId: second });
      await settle();
      deliver('acp:error', lateRefusal);
      await settle();
      expect(session.sessionId).toBe('acp-old');
      expect(session.messages).toEqual([]);
    } finally {
      vi.useRealTimers();
    }
  });
});

describe('AcpChat working directory', () => {
  it('starts the agent where the host said it ran, when a restart carries that', async () => {
    mountChat(openSession(), { cwd: '/srv/app', command: 'opencode' });
    await settle();
    expect(sent('acp:create')[0]).toMatchObject({ cwd: '/srv/app', command: 'opencode' });
  });

  it('names no directory on a normal open — the host resolves the session\'s own', async () => {
    mountChat(openSession());
    await settle();
    expect(sent('acp:create')[0].cwd).toBeUndefined();
  });
});

/**
 * A desktop switch unmounts a chat whose agent keeps running on its host. What the agent sent
 * while no chat was mounted used to go past unheard — the handlers went with the component — so
 * the remount showed a transcript with a hole in it, a turn that never ended, and no sign of a
 * permission prompt the agent was now blocked on. The lifecycle holds a bound chat's session
 * events while it is unmounted, and the remount hands them to its own handlers, once.
 */
describe('AcpChat remounted while its agent streams', () => {
  const props = { desktopId: 'desk-1', ownerProcessId: 'owner-1', command: 'opencode' };

  function assistantText(session: AiChatSession): string[] {
    return session.messages.filter((m) => m.role === 'assistant').map((m) => m.content);
  }

  function permissionRequest(requestId = 'req-1') {
    return {
      sessionId: 'acp-1',
      request: JSON.stringify({ requestId, toolCall: { title: 'Run rm' }, options: [{ optionId: 'allow', name: 'Allow' }] })
    };
  }

  it('shows what streamed during the unmount exactly once, and the permission prompt it raised', async () => {
    const { session } = await liveChat('acp-1', props);
    deliver('acp:delta', { sessionId: 'acp-1', content: 'Hello ' });
    await settle();

    await destroy();
    deliver('acp:delta', { sessionId: 'acp-1', content: 'world' });
    deliver('acp:turnFold', { sessionId: 'acp-1', fold: {
      ordinal: 1, state: 'running', startedAt: 0, endedAt: null, elapsedMs: 0,
      counts: { tools: 1, edits: 0, commands: 0, commandsFailed: 0, reads: 1, searches: 0, fetches: 0, other: 0, failed: 0 },
      latest: { id: 'call-1', kind: 'read', title: 'Read notes.md', status: 'in_progress' },
      rows: [{ id: 'call-1', kind: 'read', title: 'Read notes.md', status: 'in_progress', afterSeg: 0, folded: false, ms: 0 }],
      rowsOmitted: 0, segments: [], anchorSegment: 0, hasFold: true, awaitingUser: false
    } });
    deliver('acp:permissionRequest', permissionRequest());
    // Another agent's events are not this chat's.
    deliver('acp:delta', { sessionId: 'acp-other', content: 'NOT MINE' });
    await settle();

    const el = mountChat(session, props);
    await settle();

    // The gap is filled — once — and nothing was asked of the host to do it.
    expect(assistantText(session)).toEqual(['Hello world']);
    expect(sent('acp:attach')).toEqual([]);
    expect(el.querySelector('.acp-permission-title')?.textContent).toBe('Run rm');
    expect(session.blockedOnUser).toBe(true);
    expect(el.querySelector('.state-ring')?.getAttribute('data-state')).toBe('needs-input');
    // The daemon's fold for the tool call made in the gap is in the transcript where it happened.
    expect(session.messages.filter((m) => m.role === 'tools')).toHaveLength(1);
    expect(el.textContent).toContain('Read notes.md');

    // Live again, once: the hold is released, so nothing arrives twice.
    deliver('acp:delta', { sessionId: 'acp-1', content: '!' });
    await settle();
    expect(assistantText(session)).toEqual(['Hello world!']);
  });

  it('an idle sent during the unmount ends the turn', async () => {
    const { session } = await liveChat('acp-1', props);
    deliver('acp:delta', { sessionId: 'acp-1', content: 'Done' });
    await settle();
    expect(session.isProcessing).toBe(true);

    await destroy();
    deliver('acp:idle', { sessionId: 'acp-1' });
    await settle();

    const el = mountChat(session, props);
    await settle();
    expect(session.isProcessing).toBe(false);
    expect(session.messages.filter((m) => m.isStreaming)).toEqual([]);
    expect(el.querySelector('.state-ring')?.getAttribute('data-state')).toBe('ready');
  });

  it('a permission prompt open when the chat unmounts is still open on the remount', async () => {
    const { session } = await liveChat('acp-1', props);
    deliver('acp:permissionRequest', permissionRequest());
    await settle();

    await destroy();
    const el = mountChat(session, props);
    await settle();

    expect(el.querySelector('.acp-permission-title')?.textContent).toBe('Run rm');
    expect(session.blockedOnUser).toBe(true);
    button(el, 'Allow')!.click();
    await settle();
    expect(sent('acp:permissionResponse')).toEqual([
      expect.objectContaining({ sessionId: 'acp-1', requestId: 'req-1', optionId: 'allow' })
    ]);
  });

  it('a closed chat holds nothing', async () => {
    const { session } = await liveChat('acp-1', props);
    session.close();
    await settle();
    await destroy();
    expect(handlers.get('acp:delta')?.size ?? 0).toBe(0);
  });
});

/** B11: the daemon's turn state reaches the page store; an attach's baseline is its `acp:attached`. */
describe('AcpChat turn state', () => {
  const turn = (stateVersion: number, turnOrdinal: number, completedOrdinal: number) =>
    ({ stateVersion, turnOrdinal, completedOrdinal, uncertain: false, errorReported: false });

  it('a created session starts at zero and follows turnBegan and idle', async () => {
    agentTurns.reset();
    await liveChat('acp-t1');
    expect(agentTurns.stateOf('acp-t1')).toMatchObject({ turnOrdinal: 0, running: false });
    deliver('acp:turnBegan', { sessionId: 'acp-t1', turnState: turn(1, 1, 0) });
    expect(agentTurns.stateOf('acp-t1')?.running).toBe(true);
    deliver('acp:idle', { sessionId: 'acp-t1', turnState: turn(2, 1, 1) });
    expect(agentTurns.stateOf('acp-t1')).toMatchObject({ completedOrdinal: 1, running: false });
  });

  it('what the agent says with no turn running is shown and is no work, and a turn after it has its own message', async () => {
    agentTurns.reset();
    const { session } = await liveChat('acp-t3');
    for (const content of ['Warning: some skills ', 'were left out.']) {
      deliver('acp:update', { sessionId: 'acp-t3', kind: 'agent_message_chunk', update: {} });
      deliver('acp:delta', { sessionId: 'acp-t3', content });
    }
    expect(session.isProcessing).toBe(false);
    expect(session.messages).toMatchObject([{ content: 'Warning: some skills were left out.', isStreaming: false }]);

    deliver('acp:turnBegan', { sessionId: 'acp-t3', turnState: turn(1, 1, 0) });
    deliver('acp:delta', { sessionId: 'acp-t3', content: 'Hello' });
    expect(session.isProcessing).toBe(true);
    expect(session.messages.map((m) => m.content)).toEqual(['Warning: some skills were left out.', 'Hello']);
  });

  it('an error while a turn runs does not make the chat look ready', async () => {
    agentTurns.reset();
    const { session } = await liveChat('acp-t4');
    deliver('acp:turnBegan', { sessionId: 'acp-t4', turnState: turn(1, 1, 0) });
    deliver('acp:error', { sessionId: 'acp-t4', error: "Invalid modelId 'nope'" });
    expect(session.isProcessing).toBe(true);
    deliver('acp:idle', { sessionId: 'acp-t4', turnState: turn(2, 1, 1) });
    deliver('acp:error', { sessionId: 'acp-t4', error: "Invalid modelId 'nope'" });
    expect(session.isProcessing).toBe(false);
  });

  it('an attach replays history before its snapshot: the replay waits and drops as older', async () => {
    agentTurns.reset();
    const session = openSession();
    mountChat(session, { attachSessionId: 'acp-t2' });
    await settle();
    deliver('acp:created', { sessionId: 'acp-t2', correlationId: sent('acp:attach')[0].correlationId });
    await settle();
    expect(agentTurns.stateOf('acp-t2')).toBeUndefined(); // the synthesized created is no baseline
    deliver('acp:turnBegan', { sessionId: 'acp-t2', turnState: turn(1, 1, 0) });
    expect(agentTurns.stateOf('acp-t2')).toBeUndefined();
    deliver('acp:attached', { sessionId: 'acp-t2', busy: false, turnState: turn(5, 3, 3) });
    expect(agentTurns.stateOf('acp-t2')).toMatchObject({ turnOrdinal: 3, completedOrdinal: 3, running: false });
  });
});

describe('AcpChat signed out (D9)', () => {
  const signedOut = {
    sessionId: 'acp-1',
    reason: 'auth-required',
    agentId: 'opencode',
    agentName: 'opencode',
    loginCommand: 'opencode auth login',
    methods: [{ id: 'oauth', name: 'Sign in', description: 'Run `opencode auth login` in the terminal' }],
    message: 'opencode is signed out. Run `opencode auth login` in a terminal, then Retry.'
  };

  it('shows the card naming what to run, and the ring reads needs-input', async () => {
    const { el, session } = await liveChat('acp-1');
    deliver('acp:signedOut', signedOut);
    await settle();

    const card = el.querySelector('[data-testid="acp-signin-card"]');
    expect(card).not.toBeNull();
    expect(card!.querySelector('[data-testid="acp-signin-title"]')?.textContent).toContain('opencode is signed out');
    expect(card!.querySelector('[data-testid="acp-signin-command"]')?.textContent).toBe('opencode auth login');
    expect(session.blockedOnUser).toBe(true);
    expect(chatActivityState(session, Date.now())).toBe('needs-input');
    expect(session.status).toBe('Signed out');
  });

  it('ignores a card for some other session', async () => {
    const { el, session } = await liveChat('acp-1');
    deliver('acp:signedOut', { ...signedOut, sessionId: 'acp-other' });
    await settle();
    expect(el.querySelector('[data-testid="acp-signin-card"]')).toBeNull();
    expect(session.blockedOnUser).toBe(false);
  });

  it('a replayed card survives the attach that ends the replay', async () => {
    const session = openSession();
    const el = mountChat(session, { attachSessionId: 'acp-1' });
    await settle();
    const attach = sent('acp:attach')[0];
    deliver('acp:created', { sessionId: 'acp-1', correlationId: attach.correlationId });
    deliver('acp:signedOut', signedOut);
    deliver('acp:attached', { sessionId: 'acp-1', busy: false });
    await settle();
    expect(el.querySelector('[data-testid="acp-signin-card"]')).not.toBeNull();
    expect(session.status).toBe('Signed out');
    expect(session.blockedOnUser).toBe(true);
  });

  it('Retry re-creates the chat with the same agent, directory and prompt', async () => {
    const onRestart = vi.fn();
    const { el } = await liveChat('acp-1', {
      onRestart, command: 'opencode', cwd: '/work/p', initialPrompt: 'fix the bug'
    });
    deliver('acp:signedOut', signedOut);
    await settle();
    (el.querySelector('[data-testid="acp-signin-retry"]') as HTMLButtonElement).click();
    expect(onRestart).toHaveBeenCalledWith({ command: 'opencode', cwd: '/work/p', initialPrompt: 'fix the bug' });
  });

  it('Retry goes on with the conversation the sign-in was lost in', async () => {
    const onRestart = vi.fn();
    const { el } = await liveChat('acp-1', { onRestart, command: 'agy', cwd: '/work/p', initialPrompt: 'fix the bug' });
    deliver('acp:signedOut', { ...signedOut, conversation: 'agent-conv-1' });
    await settle();
    (el.querySelector('[data-testid="acp-signin-retry"]') as HTMLButtonElement).click();
    expect(onRestart).toHaveBeenCalledWith({ command: 'agy', cwd: '/work/p', resumeAgentSessionId: 'agent-conv-1' });
  });

  it('without a host that can reopen it, the card informs and offers no Retry', async () => {
    const { el } = await liveChat('acp-1');
    deliver('acp:signedOut', signedOut);
    await settle();
    expect(el.querySelector('[data-testid="acp-signin-retry"]')).toBeNull();
  });
});

describe('AcpChat resumed conversation', () => {
  const userChunk = (text: string) => ({
    sessionId: 'acp-1', kind: 'user_message_chunk',
    update: { sessionUpdate: 'user_message_chunk', content: { type: 'text', text } }
  });
  const transcript = (session: AiChatSession) =>
    session.messages.filter((m) => m.role === 'user' || m.role === 'assistant').map((m) => `${m.role}: ${m.content}`);

  // What agy 1.5.30 sends for a two-turn conversation on session/load (and what the host's journal
  // replays on a reattach): each prompt as user_message_chunk, each reply as agent_message_chunk.
  it('shows both sides of a replayed conversation, each turn once and in order', async () => {
    const session = openSession();
    session.open({ resumeAgentSessionId: 'agent-conv-1' });
    mountChat(session);
    await settle();
    deliver('acp:created', { sessionId: 'acp-1', correlationId: sent('acp:create')[0].correlationId, contextRestored: true });
    deliver('acp:update', userChunk('Reply with exactly: alpha'));
    deliver('acp:delta', { sessionId: 'acp-1', content: 'alpha' });
    deliver('acp:update', userChunk('Reply with exactly: beta'));
    deliver('acp:delta', { sessionId: 'acp-1', content: 'beta' });
    deliver('acp:idle', { sessionId: 'acp-1' });
    await settle();

    expect(transcript(session)).toEqual([
      'user: Reply with exactly: alpha',
      'assistant: alpha',
      'user: Reply with exactly: beta',
      'assistant: beta'
    ]);
    expect(session.messages.some((m) => m.isStreaming)).toBe(false);
    expect(session.isProcessing).toBe(false);

    // The conversation carries on below its history, not inside the last reply.
    deliver('acp:delta', { sessionId: 'acp-1', content: 'gamma' });
    await settle();
    expect(transcript(session).at(-1)).toBe('assistant: gamma');
  });

  it.each([
    { contextRestored: true, closed: ['acp-old'] },
    { contextRestored: false, closed: [] as string[] }
  ])('closes the recovered chat it replaced only when the agent resumed it ($contextRestored)', async ({ contextRestored, closed }) => {
    const session = openSession();
    session.open({ resumeAgentSessionId: 'agent-conv-1', restartOf: 'acp-old' });
    mountChat(session);
    await settle();
    deliver('acp:created', { sessionId: 'acp-1', correlationId: sent('acp:create')[0].correlationId, contextRestored });
    await settle();
    expect(sent('acp:close').map((p) => p.sessionId)).toEqual(closed);
  });

  it.each([false, true])('closes a chat it replaced in which nothing was said, also when the agent did not resume (unmounted: %s)', async (unmounted) => {
    const session = openSession();
    session.open({ resumeAgentSessionId: 'agent-conv-1', restartOf: 'acp-old', replacesUnused: true });
    mountChat(session);
    await settle();
    const { correlationId } = sent('acp:create')[0];
    if (unmounted) await destroy();
    deliver('acp:created', { sessionId: 'acp-1', correlationId, contextRestored: false });
    await settle();
    if (unmounted) mountChat(session);
    await settle();
    expect(sent('acp:close').map((p) => p.sessionId)).toEqual(['acp-old']);
    expect(session.messages.filter((m) => /could not resume the previous conversation/.test(m.content))).toHaveLength(1);
  });

  it('asks the host not to open a conversation chosen from the list twice', async () => {
    const session = openSession();
    session.open({ resumeAgentSessionId: 'agent-conv-1', fromList: true });
    mountChat(session, { resumeAgentSessionId: 'agent-conv-1' });
    await settle();
    expect(sent('acp:create')[0]).toMatchObject({ resumeAgentSessionId: 'agent-conv-1', notIfOpen: true });
  });

  it('keeps it, and says the agent does not remember it, when the refusal came while unmounted', async () => {
    const session = openSession();
    session.open({ resumeAgentSessionId: 'agent-conv-1', restartOf: 'acp-old' });
    mountChat(session);
    await settle();
    const { correlationId } = sent('acp:create')[0];
    await destroy();
    deliver('acp:created', { sessionId: 'acp-1', correlationId, contextRestored: false });
    await settle();
    mountChat(session);
    await settle();
    expect(session.sessionId).toBe('acp-1');
    expect(sent('acp:close')).toEqual([]);
    expect(session.messages.filter((m) => /could not resume the previous conversation/.test(m.content))).toHaveLength(1);
  });

  it('joins a prompt sent in several chunks into one message', async () => {
    const { session } = await liveChat('acp-1');
    deliver('acp:update', userChunk('Reply with '));
    deliver('acp:update', userChunk('exactly: alpha'));
    deliver('acp:delta', { sessionId: 'acp-1', content: 'alpha' });
    deliver('acp:update', userChunk('again'));
    await settle();
    expect(transcript(session)).toEqual(['user: Reply with exactly: alpha', 'assistant: alpha', 'user: again']);
  });

  it("shows the agent's title for the conversation", async () => {
    const { el } = await liveChat('acp-1');
    deliver('acp:update', {
      sessionId: 'acp-1', kind: 'session_info_update',
      update: { sessionUpdate: 'session_info_update', title: 'Alpha Request Response' }
    });
    await settle();
    expect(el.querySelector('[data-testid="acp-session-title"]')?.textContent).toBe('Alpha Request Response');
  });
});
