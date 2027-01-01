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
import { createAiChatSession, type AiChatSession } from '$lib/stores/ai-chat.svelte';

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

/** Types a line in the message box and sends it. */
async function say(el: HTMLElement, text: string) {
  const box = el.querySelector('textarea')!;
  box.value = text;
  box.dispatchEvent(new Event('input', { bubbles: true }));
  await settle();
  box.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
  await settle();
}

const asked = () => sent('acp:conversations');
const row = (id: string, more: Record<string, unknown> = {}) =>
  ({ id, title: `Title ${id}`, lastActivity: '2026-12-20T10:00:00Z', cwd: '/home/dev/app', folderExists: true, openIn: null, ...more });

async function answer(page: Record<string, unknown>) {
  deliver('acp:conversations:result', { correlationId: asked().at(-1)!.correlationId, supported: true, nextCursor: null, ...page });
  await settle();
}

const list = (el: HTMLElement) => el.querySelector<HTMLElement>('[data-testid="acp-resume-list"]');
const press = async (el: HTMLElement, id: string) => { el.querySelector<HTMLElement>(`[data-id="${id}"] .row`)!.click(); await settle(); };
const notes = (session: AiChatSession) => session.messages.filter((m) => m.role === 'system').map((m) => m.content);

const ways = () => ({ command: 'agy', onRestart: vi.fn(), onOpenBeside: vi.fn(), onShowChat: vi.fn<(id: string) => string | null>(() => null) });

describe('an /acp chat and its agent\'s earlier conversations', () => {
  it('/resume opens the list, searched for its words, and nothing goes to the agent', async () => {
    const { el } = await liveChat('acp-1', ways());
    await say(el, '/resume login page');
    expect(list(el)).not.toBeNull();
    expect(asked()[0]).toMatchObject({ sessionId: 'acp-1', query: 'login page' });
    expect(sent('acp:input')).toEqual([]);
    await answer({ items: [row('a')] });
    expect(el.querySelector('[data-id="a"]')?.textContent).toContain('Title a');
  });

  it('takes the place of a chat in which nothing was said', async () => {
    const props = ways();
    const { el } = await liveChat('acp-1', props);
    el.querySelector<HTMLElement>('[data-testid="acp-resume-entry"]')!.click();
    await settle();
    await answer({ items: [row('a', { cwd: '/home/dev/web' })] });
    await press(el, 'a');
    expect(props.onRestart).toHaveBeenCalledWith({ command: 'agy', cwd: '/home/dev/web', resumeAgentSessionId: 'a', fromList: true, replacesUnused: true });
    expect(props.onOpenBeside).not.toHaveBeenCalled();
    expect(list(el)).toBeNull();
  });

  it('opens beside a chat that was used', async () => {
    const props = ways();
    const { el, session } = await liveChat('acp-1', props);
    session.messages = [{ id: 'm', role: 'user', content: 'Hello', timestamp: new Date() }];
    await say(el, '/resume');
    await answer({ items: [row('a')] });
    await press(el, 'a');
    expect(props.onRestart).not.toHaveBeenCalled();
    expect(props.onOpenBeside).toHaveBeenCalledWith({ command: 'agy', cwd: '/home/dev/app', resumeAgentSessionId: 'a', fromList: true });
  });

  it('goes to the chat that has it open, and starts nothing', async () => {
    const props = ways();
    const { el } = await liveChat('acp-1', props);
    await say(el, '/resume');
    await answer({ items: [row('a', { openIn: 'acp-7' })] });
    await press(el, 'a');
    expect(props.onShowChat).toHaveBeenCalledWith('acp-7');
    expect(props.onRestart).not.toHaveBeenCalled();
  });

  it('says that a folder is gone, and stays open', async () => {
    const props = ways();
    const { el } = await liveChat('acp-1', props);
    await say(el, '/resume');
    await answer({ items: [row('a', { folderExists: false })] });
    await press(el, 'a');
    expect(el.querySelector('[data-testid="resume-failure"]')?.textContent).toBe('Its folder is gone: /home/dev/app');
    expect(props.onRestart).not.toHaveBeenCalled();
  });

  it('says so when the agent has no list', async () => {
    const { el } = await liveChat('acp-1', ways());
    await say(el, '/resume');
    await answer({ supported: false, items: [] });
    expect(el.querySelector('[data-testid="resume-unsupported"]')?.textContent).toContain('cannot open earlier conversations');
    expect(el.querySelector('[data-testid="resume-none"]')).toBeNull();
  });

  it('/acp --resume opens the list once the agent is there, and once only', async () => {
    const session = openSession();
    const props = { ...ways(), resume: true };
    const el = mountChat(session, props);
    await settle();
    expect(asked()).toEqual([]);
    deliver('acp:created', { sessionId: 'acp-1', correlationId: sent('acp:create')[0].correlationId });
    await settle();
    expect(list(el)).not.toBeNull();
    await destroy();
    host?.remove();
    expect(list(mountChat(session, props))).toBeNull();
  });
});

describe('a command the agent does not take over ACP', () => {
  for (const name of ['login', 'artifact'])
    it(`/${name} is answered in the chat, not sent`, async () => {
      const { el, session } = await liveChat('acp-1', ways());
      await say(el, `/${name}`);
      expect(sent('acp:input')).toEqual([]);
      expect(notes(session)).toHaveLength(1);
      expect(el.querySelector('textarea')!.value).toBe('');
    });

  it('goes to an agent that offers it', async () => {
    const { el } = await liveChat('acp-1', ways());
    deliver('acp:update', { sessionId: 'acp-1', kind: 'available_commands_update',
      update: { sessionUpdate: 'available_commands_update', availableCommands: [{ name: 'artifact', description: 'x' }] } });
    await settle();
    await say(el, '/artifact list');
    expect(sent('acp:input')[0]).toMatchObject({ content: '/artifact list' });
  });
});
