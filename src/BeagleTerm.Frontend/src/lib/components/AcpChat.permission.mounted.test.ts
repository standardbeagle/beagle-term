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

import AcpChat from './AcpChat.svelte';
import { createAiChatSession, type AiChatSession } from '$lib/stores/ai-chat.svelte';
import { acpChatStateOf } from '$lib/stores/acp-chat-state.svelte';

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

function select(el: HTMLElement): HTMLSelectElement {
  return el.querySelector<HTMLSelectElement>('[data-testid="acp-permission-select"]')!;
}

function systemText(session: AiChatSession): string[] {
  return session.messages.filter((m) => m.role === 'system').map((m) => String(m.content));
}

describe('AcpChat permission level', () => {
  it('asks the host to create at the user default, and at a requested level', async () => {
    const session = openSession();
    mountChat(session, { permission: 'allow-all' });
    await settle();
    expect(sent('acp:create')[0]).toMatchObject({ permission: 'allow-all', defaultPermission: 'ask' });
  });

  it('says when a caller, not the user, had the chat opened', async () => {
    const session = openSession();
    mountChat(session, { command: 'agy --dangerously-skip-permissions', openedByCaller: true });
    await settle();
    expect(sent('acp:create')[0]).toMatchObject({ openedByCaller: true });
  });

  it('shows the level the host bound the chat at, badged for Allow all', async () => {
    const session = openSession();
    const el = mountChat(session);
    await settle();
    deliver('acp:created', { sessionId: 'acp-1', correlationId: sent('acp:create')[0].correlationId, permission: 'allow-all' });
    await settle();
    expect(select(el).value).toBe('allow-all');
    expect(el.querySelector('[data-testid="acp-allow-all-badge"]')).not.toBeNull();
  });

  it('follows a change made elsewhere (the phone, another window)', async () => {
    const session = openSession();
    const el = mountChat(session);
    await settle();
    deliver('acp:created', { sessionId: 'acp-1', correlationId: sent('acp:create')[0].correlationId, permission: 'ask' });
    await settle();
    deliver('acp:permissionLevel', { sessionId: 'acp-2', level: 'allow-all' });
    await settle();
    expect(select(el).value).toBe('ask');
    deliver('acp:permissionLevel', { sessionId: 'acp-1', level: 'accept-edits' });
    await settle();
    expect(select(el).value).toBe('accept-edits');
  });

  it('sends a change to the host and shows what the host answered', async () => {
    const session = openSession();
    const el = mountChat(session);
    await settle();
    deliver('acp:created', { sessionId: 'acp-1', correlationId: sent('acp:create')[0].correlationId, permission: 'ask' });
    await settle();
    select(el).value = 'accept-edits';
    select(el).dispatchEvent(new Event('change', { bubbles: true }));
    await settle();
    const request = sent('acp:setPermission')[0];
    expect(request).toMatchObject({ sessionId: 'acp-1', level: 'accept-edits', sessionManagerId: 'sm-1' });
    expect(select(el).value, 'the header showed a level the host had not reported').toBe('ask');
    deliver('acp:setPermission:result', { correlationId: request.correlationId, sessionId: 'acp-1', level: 'accept-edits', answered: [] });
    await settle();
    expect(select(el).value).toBe('accept-edits');
  });

  it('says so in the chat when the host refuses a change', async () => {
    const session = openSession();
    const el = mountChat(session);
    await settle();
    deliver('acp:created', { sessionId: 'acp-1', correlationId: sent('acp:create')[0].correlationId, permission: 'ask' });
    await settle();
    select(el).value = 'accept-edits';
    select(el).dispatchEvent(new Event('change', { bubbles: true }));
    await settle();
    const request = sent('acp:setPermission')[0];
    deliver('acp:setPermission:error', { correlationId: request.correlationId, error: 'Allow all is set only by the user' });
    await settle();
    expect(select(el).value).toBe('ask');
    expect(systemText(session).some((t) => t.startsWith('Permissions not changed'))).toBe(true);
  });

  it('records each automatic approval in the chat, and takes down the prompt it answered', async () => {
    const { session, el } = await liveChat('acp-1');
    deliver('acp:permissionRequest', {
      sessionId: 'acp-1',
      request: JSON.stringify({ requestId: 'req-1', toolCall: { title: 'Run npm test' }, options: [{ optionId: 'allow', name: 'Allow' }] })
    });
    await settle();
    expect(el.querySelector('.acp-permission')).not.toBeNull();

    deliver('acp:permissionAutoApproved', {
      sessionId: 'acp-1', requestId: 'req-1', title: 'Run npm test', optionId: 'allow', optionName: 'Allow', level: 'allow-all'
    });
    await settle();
    expect(el.querySelector('.acp-permission')).toBeNull();
    expect(systemText(session)).toContain('Approved automatically (Allow all): Run npm test — “Allow”');
  });

  it('puts two approvals asked at once to the user one after the other, each answer going to its own request', async () => {
    const { el } = await liveChat('acp-1');
    for (const id of ['one', 'two']) {
      deliver('acp:permissionRequest', {
        sessionId: 'acp-1',
        request: JSON.stringify({ requestId: id, toolCall: { title: `Run ${id}` }, options: [{ optionId: `allow-${id}`, name: 'Allow', kind: 'allow_once' }] })
      });
    }
    await settle();
    for (const id of ['one', 'two']) {
      const card = el.querySelector('.acp-permission');
      expect(card?.textContent).toContain(`Run ${id}`);
      [...card!.querySelectorAll('button')].find((b) => b.textContent?.trim() === 'Allow')!.click();
      await settle();
    }
    expect(sent('acp:permissionResponse').map((r) => [r.requestId, r.optionId])).toEqual([['one', 'allow-one'], ['two', 'allow-two']]);
    expect(el.querySelector('.acp-permission')).toBeNull();
  });

  const twoOptions = [{ optionId: 'yes', name: 'Allow', kind: 'allow_once' }, { optionId: 'no', name: 'Deny', kind: 'reject_once' }];
  const permission = (requestId: string, more: object = {}) => deliver('acp:permissionRequest', {
    sessionId: 'acp-1', request: JSON.stringify({ requestId, toolCall: { toolCallId: `c-${requestId}`, title: `Run ${requestId}` }, options: twoOptions, ...more })
  });
  const byId = (el: HTMLElement, id: string) => el.querySelector<HTMLElement>(`[data-testid="${id}"]`);

  it('counts what waits, and goes on waiting for the user while one is open', async () => {
    const { el, session } = await liveChat('acp-1');
    permission('one');
    await settle();
    expect(byId(el, 'acp-asks-count')).toBeNull();
    permission('two');
    await settle();
    expect(byId(el, 'acp-asks-count')!.textContent).toContain('1 of 2');
    deliver('acp:permissionResolved', { sessionId: 'acp-1', requestId: 'one', optionId: 'yes' });
    await settle();
    expect(el.querySelector('.acp-permission')!.textContent).toContain('Run two');
    expect(byId(el, 'acp-asks-count')).toBeNull();
    expect([session.providerNeedsInput, session.status]).toEqual([true, 'Permission requested...']);
  });

  it('makes a yes and a no look different, and sends a reason for a no as a message behind it', async () => {
    const { el, session } = await liveChat('acp-1');
    session.isProcessing = true;
    acpChatStateOf(session).queueSupported = true;
    permission('one');
    await settle();
    const button = (name: string) => [...el.querySelectorAll<HTMLButtonElement>('.acp-option-btn')].find((b) => b.textContent!.trim() === name)!;
    expect([button('Allow').classList.contains('deny'), button('Deny').classList.contains('deny')]).toEqual([false, true]);

    byId(el, 'acp-deny-explain')!.click();
    await settle();
    const send = byId(el, 'acp-deny-with-reason') as HTMLButtonElement;
    expect(send.disabled).toBe(true);
    const box = byId(el, 'acp-deny-reason-text') as HTMLTextAreaElement;
    box.value = 'use the test database';
    box.dispatchEvent(new Event('input', { bubbles: true }));
    await settle();
    send.click();
    await settle();
    expect(sent('acp:permissionResponse')).toMatchObject([{ requestId: 'one', optionId: 'no' }]);
    expect(sent('acp:queue')).toMatchObject([{ op: 'add', text: 'I denied “Run one”: use the test database' }]);
  });

  it('offers a standing answer where everything is asked, with what it covers on the card', async () => {
    const { el } = await liveChat('acp-1');
    permission('one', { review: { reason: null, risky: false, canRemember: true, subject: 'npm test' } });
    await settle();
    expect(byId(el, 'acp-review-reason')).toBeNull();
    expect(el.querySelector('.acp-permission-title')!.textContent).toBe('Run one');
    expect(byId(el, 'acp-permission-scope')!.textContent).toMatch(/in this project only, and only for exactly\s+npm test/);
    expect(byId(el, 'acp-review-always')).not.toBeNull();
  });

  it('says which subagent asks, by name where there is only one it can be', async () => {
    const { el } = await liveChat('acp-1');
    const fold = (...names: string[]) => deliver('acp:turnFold', { sessionId: 'acp-1', fold: {
      ordinal: 1, state: 'running', hasFold: true, anchorSegment: 0, segments: [], counts: {},
      rows: [...names.map((name) => ({ id: name, kind: 'other', title: 'invoke', status: 'completed', subagent: { name, task: `Task of ${name}`, type: null, state: null } })),
        { id: 'c-one', kind: 'execute', title: 'Run one', status: 'pending', awaitingUser: true, bySubagent: true }]
    } });
    permission('one');
    fold('Tester');
    await settle();
    expect(byId(el, 'acp-permission-asked-by')!.textContent).toContain('Tester: Task of Tester');
    fold('Tester', 'Reader');
    await settle();
    expect(byId(el, 'acp-permission-asked-by')!.textContent).toContain('one of Tester, Reader (the agent does not say which)');
    expect(el.textContent).toContain('started, its end is not reported');
  });

  it('carries the level to the chat a sign-in Retry starts, never the typed flag’s', async () => {
    const onRestart = vi.fn();
    const { el } = await liveChat('acp-1', { command: 'agy --dangerously-skip-permissions', onRestart });
    deliver('acp:permissionLevel', { sessionId: 'acp-1', level: 'ask' });
    deliver('acp:signedOut', { sessionId: 'acp-1', reason: 'auth-required', agent: 'Antigravity', command: 'agy', loginCommand: 'agy', methods: [] });
    await settle();
    const retry = [...el.querySelectorAll('button')].find((b) => /retry/i.test(b.textContent ?? ''));
    expect(retry, 'no Retry on the signed-out card').toBeTruthy();
    retry!.click();
    await settle();
    expect(onRestart).toHaveBeenCalledWith(expect.objectContaining({ command: 'agy --dangerously-skip-permissions', permission: 'ask' }));
  });

  const ask = (review: Record<string, unknown>) => JSON.stringify({
    requestId: 'req-9', toolCall: { title: 'Harmless listing', kind: 'execute' },
    options: [{ optionId: 'allow', name: 'Allow', kind: 'allow_once' }, { optionId: 'deny', name: 'Deny', kind: 'reject_once' }], review
  });

  it('shows why a review asks, and the command itself rather than the agent’s title for it', async () => {
    const { el } = await liveChat('acp-1');
    deliver('acp:permissionRequest', { sessionId: 'acp-1', request: ask({ reason: 'deletes files', risky: true, canRemember: true, subject: 'rm -rf src' }) });
    await settle();
    expect(el.querySelector('[data-testid="acp-review-reason"]')!.textContent).toContain('deletes files');
    expect(el.querySelector('.acp-permission-title')!.textContent).toBe('rm -rf src');
  });

  it('answers "always allow" only once the host has kept it', async () => {
    const { el } = await liveChat('acp-1');
    deliver('acp:permissionRequest', { sessionId: 'acp-1', request: ask({ reason: 'pushes', risky: true, canRemember: true, subject: 'git push' }) });
    await settle();
    el.querySelector<HTMLButtonElement>('[data-testid="acp-review-always"]')!.click();
    await settle();
    const rule = sent('acp:reviewRule')[0];
    expect(rule).toMatchObject({ sessionId: 'acp-1', permissionId: 'req-9', answer: 'allow' });
    expect(sent('acp:permissionResponse')).toEqual([]);
    deliver('acp:reviewRule:result', { correlationId: rule.correlationId, id: 'x' });
    await settle();
    expect(sent('acp:permissionResponse')[0]).toMatchObject({ requestId: 'req-9', optionId: 'allow' });
  });

  it('keeps the question when the answer could not be kept, and offers no "always" for what was not read', async () => {
    const { el, session } = await liveChat('acp-1');
    deliver('acp:permissionRequest', { sessionId: 'acp-1', request: ask({ reason: 'pushes', risky: true, canRemember: true, subject: 'git push' }) });
    await settle();
    el.querySelector<HTMLButtonElement>('[data-testid="acp-review-always"]')!.click();
    await settle();
    deliver('acp:reviewRule:error', { correlationId: sent('acp:reviewRule')[0].correlationId, error: 'disk full' });
    await settle();
    expect(sent('acp:permissionResponse')).toEqual([]);
    expect(el.querySelector('[data-testid="acp-review-reason"]')).not.toBeNull();
    expect(systemText(session).some((t) => t.startsWith('Not remembered'))).toBe(true);
    deliver('acp:permissionRequest', { sessionId: 'acp-1', request: ask({ reason: 'runs another command', risky: false, canRemember: false, subject: null }) });
    await settle();
    expect(el.querySelector('[data-testid="acp-review-always"]')).toBeNull();
  });

  it('records what a review allowed with its reason, and offers "always ask" for it', async () => {
    const { el, session } = await liveChat('acp-1');
    deliver('acp:permissionLevel', { sessionId: 'acp-1', level: 'review' });
    deliver('acp:permissionAutoApproved', { sessionId: 'acp-1', requestId: 'r7', title: 'Harmless', optionId: 'allow', level: 'review', reason: 'runs the project’s tests', subject: 'npm test' });
    await settle();
    expect(systemText(session)).toContain('Allowed by BeagleTerm: runs the project’s tests — npm test');
    el.querySelector<HTMLButtonElement>('[data-testid="acp-review-always-ask"]')!.click();
    await settle();
    expect(sent('acp:reviewRule')[0]).toMatchObject({ permissionId: 'r7', answer: 'ask' });
  });

  it('shows the changes an agent sent with its question, and says so when an edit came without', async () => {
    const { el } = await liveChat('acp-1');
    const asks = (requestId: string, toolCall: object) => deliver('acp:permissionRequest', {
      sessionId: 'acp-1', request: JSON.stringify({ requestId, toolCall, options: [{ optionId: 'allow', name: 'Allow' }] })
    });
    asks('d1', { title: 'Edit a.ts', kind: 'edit', content: [
      { type: 'content', content: { type: 'text', text: 'why' } }, { type: 'diff', path: '/w/a.ts', oldText: 'a\nb\n', newText: 'a\nB\u202e\n' }
    ] });
    await settle();
    const changes = el.querySelector('[data-testid="acp-permission-changes"]')!;
    expect(changes.querySelector('.path')!.textContent).toBe('/w/a.ts');
    expect([...changes.querySelectorAll('.row')].map((r) => r.textContent!.trim())).toEqual(['a', '−b', '+B⟨U+202E⟩']);
    el.querySelector<HTMLButtonElement>('.acp-option-btn')!.click();
    await settle();
    asks('d2', { title: 'Edit b.ts', kind: 'edit' });
    await settle();
    expect(el.textContent).toContain('The agent did not send what it would change.');
  });

  it('says when the agent’s own mode skips the questions the level promises', async () => {
    const { el } = await liveChat('acp-1');
    deliver('acp:configOptions', { sessionId: 'acp-1', options: [], skipsQuestions: 'Full access' });
    await settle();
    expect(el.querySelector('[data-testid="acp-mode-warning"]')!.textContent).toContain('Full access');
    deliver('acp:configOptions', { sessionId: 'acp-1', options: [], skipsQuestions: null });
    await settle();
    expect(el.querySelector('[data-testid="acp-mode-warning"]')).toBeNull();
  });
});

describe('What an /acp agent did, in the chat', () => {
  const byId = (el: HTMLElement, id: string) => el.querySelector<HTMLElement>(`[data-testid="${id}"]`);
  const button = (el: HTMLElement, name: RegExp) => [...el.querySelectorAll<HTMLButtonElement>('button')].find((b) => name.test(b.textContent!.trim()))!;
  const ended = (rows: object[]) => deliver('acp:turnFold', { sessionId: 'acp-1', fold: {
    ordinal: 1, state: 'completed', hasFold: true, anchorSegment: 0, segments: [], counts: { tools: rows.length }, rows
  } });

  it('opens a row on what its command printed and how it ended, and on the lines its edit changed', async () => {
    const { el } = await liveChat('acp-1');
    ended([
      { id: 'run', kind: 'execute', title: 'make', status: 'failed', exitCode: 3, folded: false, ms: 2000 },
      { id: 'edit', kind: 'edit', title: 'a.txt', status: 'completed', folded: false, ms: 1000 },
      { id: 'plain', kind: 'execute', title: 'ls', status: 'completed', folded: false, ms: 1000 },
      { id: 'no', kind: 'execute', title: 'rm x', status: 'denied', folded: false, ms: 1000 }
    ]);
    deliver('acp:callResult', { sessionId: 'acp-1', id: 'run', output: 'before\r\nwrong\u202e\n', omitted: 12 });
    deliver('acp:callResult', { sessionId: 'acp-1', id: 'edit', changes: [{ path: '/w/a.txt', before: 'old\n', after: 'new\n', cut: false }] });
    await settle();
    const rows = [...el.querySelectorAll<HTMLElement>('[data-testid="turn-fold-row"]')];
    expect(rows[0].textContent).toContain('exit 3 after 2s');
    expect(rows[3].textContent).toContain('denied by you, not run');
    // An agent that sends neither keeps its plain row.
    expect(rows[2].querySelector('button')).toBeNull();
    rows[0].querySelector('button')!.click();
    rows[1].querySelector('button')!.click();
    await settle();
    expect(rows[0].querySelector('pre')!.textContent).toBe('before\nwrong⟨U+202E⟩');
    expect(rows[0].textContent).toContain('12 characters left out');
    expect([...rows[1].querySelectorAll('.row')].map((r) => r.textContent!.trim())).toEqual(['−old', '+new']);
  });

  it('asks about a plan once the turn is over, and answers with a message in the mode that carries it out', async () => {
    const { el, session } = await liveChat('acp-1');
    session.agentCwd = '/w/my app';
    session.isProcessing = true;
    deliver('acp:configOptions', { sessionId: 'acp-1', options: [{ id: 'mode', name: 'Mode', type: 'select', currentValue: 'plan',
      options: [{ value: 'default', name: 'Default' }, { value: 'plan', name: 'Plan' }] }] });
    deliver('acp:callResult', { sessionId: 'acp-1', id: 'p', plan: { text: '# Paint it blue\n\n**In [a.js](file:///w/my%20app/src/a.js)**, not [b](file:///etc/b)', cut: false } });
    await settle();
    expect(byId(el, 'acp-plan')).toBeNull();
    deliver('acp:idle', { sessionId: 'acp-1' });
    await settle();
    expect(byId(el, 'acp-plan')!.textContent).toContain('Paint it blue');
    expect(byId(el, 'acp-plan')!.textContent).toMatch(/\[a\.js\]\(src\/a\.js\).*file:\/\/\/etc\/b/);
    expect(session.providerNeedsInput).toBe(true);

    button(el, /Change the plan/).click();
    await settle();
    const box = byId(el, 'permission-reason') as HTMLTextAreaElement;
    box.value = 'Green';
    box.dispatchEvent(new Event('input', { bubbles: true }));
    await settle();
    button(el, /Ask for this change/).click();
    await settle();
    expect(sent('acp:input').at(-1)!.content).toMatch(/Change the plan[^]*Green/);
    expect(sent('acp:setConfigOption')).toEqual([]);
    expect(byId(el, 'acp-plan')).toBeNull();

    deliver('acp:callResult', { sessionId: 'acp-1', id: 'p2', plan: { text: '# Paint it green', cut: false } });
    deliver('acp:idle', { sessionId: 'acp-1' });
    await settle();
    expect(byId(el, 'plan-change')).not.toBeNull();
    // Refused: the plan stays open, and the agent hears no yes it would not carry out.
    button(el, /Approve$/).click();
    await settle();
    deliver('acp:error', { sessionId: 'acp-1', correlationId: sent('acp:setConfigOption')[0].correlationId, error: 'Failed to set mode: no' });
    await settle();
    expect(byId(el, 'acp-plan')).not.toBeNull();
    expect(byId(el, 'permission-failure')!.textContent).toContain('did not leave its mode');
    expect(sent('acp:input')).toHaveLength(1);
    button(el, /Approve$/).click();
    await settle();
    expect(sent('acp:input')).toHaveLength(1);
    deliver('acp:setConfigOption:result', { sessionId: 'acp-1', correlationId: sent('acp:setConfigOption')[1].correlationId });
    await settle();
    const order = mockSend.mock.calls.map((c) => c[0]).filter((t) => t === 'acp:setConfigOption' || t === 'acp:input');
    expect(order).toEqual(['acp:input', 'acp:setConfigOption', 'acp:setConfigOption', 'acp:input']);
    expect(sent('acp:setConfigOption')[0]).toMatchObject({ optionId: 'mode', value: 'default' });
    expect(session.messages.at(-1)).toMatchObject({ role: 'user', content: 'I approve the plan. Carry it out.' });
  });

  it('does not approve a plan the user rejected while the agent left its mode', async () => {
    const { el } = await liveChat('acp-1');
    deliver('acp:configOptions', { sessionId: 'acp-1', options: [{ id: 'mode', name: 'Mode', type: 'select', currentValue: 'plan',
      options: [{ value: 'default', name: 'Default' }, { value: 'plan', name: 'Plan' }] }] });
    deliver('acp:callResult', { sessionId: 'acp-1', id: 'p', plan: { text: '# Paint it blue', cut: false } });
    deliver('acp:idle', { sessionId: 'acp-1' });
    await settle();
    button(el, /Approve$/).click();
    await settle();
    button(el, /Reject$/).click();
    await settle();
    deliver('acp:setConfigOption:result', { sessionId: 'acp-1', correlationId: sent('acp:setConfigOption')[0].correlationId });
    await settle();
    expect(sent('acp:input').map((m) => m.content)).toEqual(['I do not approve the plan. Do not carry it out.']);
    expect(mockSend.mock.calls.some((c) => JSON.stringify(c).includes('I approve the plan'))).toBe(false);
  });

  it('takes the change of an edit from its call where the request has none', async () => {
    const { el } = await liveChat('acp-1');
    deliver('acp:callResult', { sessionId: 'acp-1', id: 'e', changes: [{ path: '/w/a.txt', before: 'old\n', after: 'new\n', cut: false }] });
    deliver('acp:permissionRequest', { sessionId: 'acp-1', request: JSON.stringify({ requestId: 'r', options: [], toolCall: { toolCallId: 'e', title: 'Edit', kind: 'edit' } }) });
    await settle();
    expect(byId(el, 'acp-permission-changes')!.textContent).toContain('new');
  });

  it('says of a stopped subagent that it was interrupted', async () => {
    const { el } = await liveChat('acp-1');
    ended([{ id: 's', kind: 'other', title: 'task', status: 'interrupted', folded: false, ms: 1000, subagent: { name: 'Tester', task: 'x\u202ey', type: null, state: 'in_progress' } }]);
    await settle();
    const row = el.querySelector('[data-testid="turn-fold-row"]')!.textContent;
    expect(row).toContain('interrupted after 1s');
    expect(row).toContain('x⟨U+202E⟩y');
  });

  it('keeps a question with the answer that was chosen, and never shows a secret one', async () => {
    const { el, session } = await liveChat('acp-1');
    deliver('acp:permissionRequest', { sessionId: 'acp-1', request: JSON.stringify({ requestId: 'q', kind: 'elicitation', elicitation: {
      mode: 'form', message: 'Two things', requestedSchema: { type: 'object', properties: {
        colour: { type: 'string', title: 'Which colour?', oneOf: [{ const: 'b', title: 'Blue' }] },
        key: { type: 'string', title: 'The key?', format: 'password' }
      } }
    } }) });
    await settle();
    deliver('acp:permissionResolved', { sessionId: 'acp-1', requestId: 'q', answer: { action: 'accept', content: { colour: 'b', key: 'hush' } } });
    await settle();
    const answers = byId(el, 'answers')!;
    expect([...answers.querySelectorAll('dt, dd')].map((d) => d.textContent)).toEqual(['Which colour?', 'Blue', 'The key?', 'Given, not shown']);
    expect(JSON.stringify(session.messages)).not.toContain('hush');
  });
});
