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
