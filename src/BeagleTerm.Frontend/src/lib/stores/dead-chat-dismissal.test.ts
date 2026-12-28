// @vitest-environment happy-dom
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

/**
 * A chat with no agent behind it any more stays in the dock and the rail as "disconnected". It goes with one press, and
 * that press deletes nothing: every other close of a chat ends its agent and discards the conversation its host keeps.
 */
const { handlers, mockSend, host } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  host: { state: 'connected' }
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {}),
  getConnectionStatus: vi.fn(() => 'connected')
}));

// Svelte's client build: the server build's flushSync renders nothing a store changed.
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return { ...(await vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module))), setContext: vi.fn() };
});

vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    connectingMessageFor: () => null,
    get sessionManagers() { return new Map(); },
    getSessionManager: vi.fn((id: string) => (id === 'sm-1' ? { id, state: host.state } : undefined)),
    createSessionManager: vi.fn(() => Promise.resolve({ sessionManagerId: 'sm-1' })),
    adoptSessionManager: vi.fn(),
    reconnect: vi.fn()
  }
}));

import { flushSync } from 'svelte';
import { withEffectRoot } from '$lib/utils/effect-root.svelte';
import { createOverlayManager } from './overlay-manager.svelte';
import { desktopStore } from './desktop.svelte';
import { interruptions } from './interruptions.svelte';
import { clearActionFor } from './process-clear';

let dispose = () => {};

/** A chat that was bound to agent `a-1` on `sm-1` and is connected no more, on its own row of desktop d1. */
function deadChat() {
  const root = withEffectRoot(() => createOverlayManager(() => {}));
  dispose = root.dispose;
  const overlay = root.value.getOrCreateOverlay('d1');
  root.value.handlePtyRequest(overlay, { type: 'claude', args: [], sessionManagerId: 'sm-1' });
  const slot = overlay.chatsOf('claude')[0];
  slot.session.sessionId = 'a-1';
  slot.session.isConnected = false;
  slot.session.pendingStart = null;
  flushSync();
  mockSend.mockClear();
  return { overlay, slot, processId: slot.processId! };
}

beforeEach(() => {
  host.state = 'connected';
  desktopStore.initialize();
  for (const h of handlers.get('desktop:restored') ?? []) {
    h({ desktops: [{ id: 'd1', name: 'd1', sortOrder: 0, isActive: true, foregroundProcessId: 'p0', attachments: [],
      processes: [{ id: 'p0', name: 'PowerShell', type: 'powershell', state: 'running', isForeground: true }] }] });
  }
});
afterEach(() => {
  dispose();
  interruptions.clearSession('a-1');
  desktopStore.cleanup();
  handlers.clear();
});

describe('a chat disconnected for good', () => {
  it('goes with one press, and only the window forgets it', () => {
    const { overlay, slot, processId } = deadChat();

    const clear = clearActionFor('d1', processId);
    expect(clear?.removesProcess).toBe(true);
    clear!.run();

    expect(overlay.chatsOf('claude')).toEqual([]);
    expect(desktopStore.desktops[0].processes.some((p) => p.id === processId)).toBe(false);
    // What the chat's teardown reads: it ends nothing on the host.
    expect(slot.session.keepOnHost).toBe(true);
    const types = mockSend.mock.calls.map(([type]) => type);
    expect(mockSend).toHaveBeenCalledWith('desktop:forgetAttachment', { id: 'a-1' });
    expect(types).not.toContain('acp:close');
    expect(types).not.toContain('process:kill');
    expect(types).not.toContain('process:transcript');
  });

  it.each([
    ['is connected', (c: ReturnType<typeof deadChat>) => { c.slot.session.isConnected = true; }],
    ['another window holds, a terminal goes on with, or that is silent', (c: ReturnType<typeof deadChat>) => { c.slot.session.agentMayRun = true; }],
    ['starts again', (c: ReturnType<typeof deadChat>) => { c.slot.session.pendingStart = { kind: 'attach' } as never; }],
    ['is on a computer that cannot be reached', () => { host.state = 'disconnected'; }]
  ])('is not offered for a chat that %s', (_, make) => {
    const chat = deadChat();
    expect(clearActionFor('d1', chat.processId)?.removesProcess).toBe(true);
    make(chat);
    expect(clearActionFor('d1', chat.processId)).toBeNull();
  });
});
