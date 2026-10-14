// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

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

// The bus is stubbed; the process store, rpc layer and agent-close are real, so the close is
// exercised down to the wire.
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

import ClaudeChat from './ClaudeChat.svelte';
import { createAiChatSession, type AiChatSession } from '$lib/stores/ai-chat.svelte';
import { processStore } from '$lib/stores/process.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function mountChat(session: AiChatSession, props: Record<string, unknown> = {}) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ClaudeChat as never, {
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

/** Feeds JSONL records to a process's output stream, as the daemon does (base64 of the bytes). */
function output(processId: string, ...records: object[]) {
  const text = records.map((r) => JSON.stringify(r) + '\n').join('');
  deliver('process:output', { processId, data: btoa(text) });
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

/** Spawns, and answers the spawn: a live chat bound to `processId`. */
async function liveChat(processId = 'proc-1', props: Record<string, unknown> = {}) {
  const session = openSession();
  mountChat(session, props);
  await settle();
  const spawn = sent('process:spawn')[0];
  deliver('process:spawned', { correlationId: spawn.correlationId, processId, pid: 1, sessionManagerId: 'sm-1' });
  output(processId, { type: 'system', subtype: 'init', session_id: 'cli-1', model: 'm' });
  await settle();
  return session;
}

beforeEach(() => {
  processStore.initialize();
});

afterEach(async () => {
  await destroy();
  host?.remove();
  host = null;
  processStore.cleanup();
  handlers.clear();
  mockSend.mockReset();
  toasts.length = 0;
});

describe('ClaudeChat close', () => {
  it('forgets the desktop record only once the kill is confirmed', async () => {
    const session = await liveChat('proc-1');
    mockSend.mockClear();

    session.close();
    await destroy();
    await settle();

    const [kill] = sent('process:kill');
    expect(kill).toMatchObject({ processId: 'proc-1', sessionManagerId: 'sm-1' });
    // Not yet: the kill has not been answered.
    expect(sent('desktop:forgetAttachment')).toEqual([]);

    deliver('process:killed', { processId: 'proc-1' });
    await settle();
    expect(sent('desktop:forgetAttachment')).toEqual([{ id: 'proc-1' }]);
    expect(toasts).toHaveLength(0);
  });

  it('keeps the record and tells the user when the kill is refused', async () => {
    const session = await liveChat('proc-1');
    mockSend.mockClear();

    session.close();
    await destroy();
    await settle();
    deliver('process:error', { error: 'bridge down', correlationId: sent('process:kill')[0].correlationId });
    await settle();

    expect(sent('desktop:forgetAttachment')).toEqual([]);
    expect(toasts).toHaveLength(1);
    expect(toasts[0][0]).toBe('Could not close the Claude chat');
  });

  it('does not try to close a process that already exited', async () => {
    const session = await liveChat('proc-1');
    deliver('process:exited', { processId: 'proc-1', exitCode: 0 });
    await settle();
    mockSend.mockClear();

    session.close();
    await destroy();
    await settle();

    expect(sent('process:kill')).toEqual([]);
    expect(toasts).toHaveLength(0);
  });

  it('an incidental unmount (not a close) stops nothing', async () => {
    await liveChat('proc-1');
    mockSend.mockClear();

    await destroy();
    await settle();

    expect(sent('process:kill')).toEqual([]);
    expect(sent('desktop:forgetAttachment')).toEqual([]);
  });
});
