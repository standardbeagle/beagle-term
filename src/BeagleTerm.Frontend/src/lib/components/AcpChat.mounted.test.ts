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
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
vi.mock('$lib/stores/notifications.svelte', () => ({
  notificationStore: { showToast: (...args: string[]) => toasts.push(args) }
}));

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
