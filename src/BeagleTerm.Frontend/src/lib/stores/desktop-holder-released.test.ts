import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

/**
 * A pane refused as "held by another window" may have been refused by THIS window's own previous
 * connection, which the host had not noticed was dead (the tablet's SSH link dropped and came back;
 * the hub kept the old connection as live holder of every terminal). Once the backend has told the
 * host so (`client.supersede`), it sends `connection:holderReleased`, and every pane held by one of
 * those connections is reattached with no takeover to ask for. A pane held by anyone else is left.
 */

const handlers = new Map<string, Set<(payload: unknown) => void>>();
const mockSend = vi.fn();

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

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    connectingMessageFor: () => null,
    get sessionManagers() { return new Map(); },
    getSessionManager: vi.fn(),
    getCwd: () => '/work',
    createSessionManager: vi.fn(),
    adoptSessionManager: vi.fn(),
    reconnect: vi.fn(),
  }
}));

const mockAttachProcess = vi.fn();
vi.mock('$lib/stores/process.svelte', () => ({
  processStore: {
    adoptProcess: vi.fn(),
    attachProcess: (...args: unknown[]) => mockAttachProcess(...args),
    foregroundProcess: vi.fn(),
    onOutput: vi.fn(() => () => {}),
    interruptProcesses: vi.fn(),
  }
}));

import { desktopStore } from './desktop.svelte';
import { interruptions } from './interruptions.svelte';

// Ends the requests a test leaves open, which would otherwise run out during a later test or file.
afterEach(() => desktopStore.cleanup());

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

describe('process:recovered', () => {
  beforeEach(() => {
    mockAttachProcess.mockClear();
    interruptions.reset();
    desktopStore.cleanup();
    desktopStore.initialize();
  });

  it('does what Retry now does, by itself, and touches neither a loss nor another window\'s terminal', () => {
    const retry = vi.fn();
    interruptions.report({ sessionManagerId: 'sm', sessionIds: ['p-late'], reason: 'unverified', detail: 'Still running.', retry });
    interruptions.report({ sessionManagerId: 'sm', sessionIds: ['p-held'], reason: 'held-elsewhere', holderClientId: 'w2' });
    interruptions.report({ sessionManagerId: 'sm', sessionIds: ['p-lost'], reason: 'daemon-restarted' });

    emit('process:recovered', { processIds: ['p-late', 'p-held', 'p-lost', 'p-unknown'] });
    emit('process:recovered', {});

    expect(retry).toHaveBeenCalledTimes(1);
    expect(mockAttachProcess).not.toHaveBeenCalled();
    expect(interruptions.entryFor('p-held')?.reason).toBe('held-elsewhere');
    // Nothing on screen shows it, so there is nothing to bring back (recovered-terminals.test.ts has the ones that are).
    expect(interruptions.entryFor('p-lost')?.reason).toBe('daemon-restarted');
  });
});

describe('connection:holderReleased', () => {
  beforeEach(() => {
    mockSend.mockClear();
    mockAttachProcess.mockClear();
    interruptions.reset();
    desktopStore.cleanup();
    desktopStore.initialize();
  });

  it('reattaches the panes held by the released connection, and clears their prompt', () => {
    interruptions.report({ sessionManagerId: 'sm-hub', sessionIds: ['p-bifrost', 'p-agnt'],
      reason: 'held-elsewhere', holderClientId: 'old-client' });
    interruptions.report({ sessionManagerId: 'sm-hub', sessionIds: ['p-other'],
      reason: 'held-elsewhere', holderClientId: 'another-window' });

    emit('connection:holderReleased', { connectionKey: 'user@hub:22', clientIds: ['old-client'] });

    expect(mockAttachProcess.mock.calls.map((c) => c[0]).sort()).toEqual(['p-agnt', 'p-bifrost']);
    expect(interruptions.entryFor('p-bifrost')).toBeUndefined();
    expect(interruptions.entryFor('p-agnt')).toBeUndefined();
    // Another window's hold is a real one: still asked about, never taken silently.
    expect(interruptions.entryFor('p-other')?.reason).toBe('held-elsewhere');
  });

  it('does nothing when no listed connection held anything', () => {
    interruptions.report({ sessionManagerId: 'sm-hub', sessionIds: ['p-other'],
      reason: 'held-elsewhere', holderClientId: 'another-window' });

    emit('connection:holderReleased', { connectionKey: 'user@hub:22', clientIds: ['old-client'] });
    emit('connection:holderReleased', {});

    expect(mockAttachProcess).not.toHaveBeenCalled();
    expect(interruptions.entryFor('p-other')?.reason).toBe('held-elsewhere');
  });
});
