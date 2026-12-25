import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

/**
 * Restore must hand the backend the session-manager id for LOCAL sessions too.
 *
 * The backend registers a session's context under this id, which is what every later
 * message names the session by. The new-process path (process-state.svelte.ts) always sent
 * it; the restore path sent it only on the remote branch. So a session created inside the
 * app worked and the same session after a restart did not — and "after a restart" is every
 * launch, because restore is what rebuilds the desktops.
 *
 * The visible failure was `/acp` on a restored local session: "session '<id>' has no
 * resolvable working directory". Anything else that asks where a session is — git, a PTY's
 * start directory, an agent's cwd — resolved to nothing the same way.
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

const mockGetSessionManager = vi.fn();
const mockCreateSessionManager = vi.fn((..._args: any[]) =>
  Promise.resolve({ sessionManagerId: 'sm-local-fresh' })
);
const mockSessionManagers = new Map<string, { connectionUri: string | null }>();
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    // Scoped connect-progress text (see session-manager.svelte.ts): the desktop facade reads it
    // per session rather than as one global string, so the mock must answer per session too.
    connectingMessageFor: () => null,
    get sessionManagers() { return mockSessionManagers; },
    getSessionManager: (...args: unknown[]) => mockGetSessionManager(...args),
    createSessionManager: (...args: unknown[]) => mockCreateSessionManager(...args),
    adoptSessionManager: vi.fn(),
    reconnect: vi.fn(),
  }
}));

vi.mock('$lib/stores/process.svelte', () => ({
  processStore: {
    adoptProcess: vi.fn(),
    foregroundProcess: vi.fn(),
    onOutput: vi.fn(() => () => {}),
  }
}));

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

function sent(type: string) {
  return mockSend.mock.calls.filter((c) => c[0] === type).map((c) => c[1] as Record<string, unknown>);
}

import { desktopStore } from './desktop.svelte';

// Ends the requests a test leaves open, which would otherwise run out during a later test or file.
afterEach(() => desktopStore.cleanup());

/** Restores one desktop holding a single local PowerShell process. */
function restoreLocalDesktop() {
  emit('desktop:restored', {
    desktops: [{
      id: 'd1',
      name: 'Desktop 1',
      sortOrder: 0,
      isActive: true,
      foregroundProcessId: 'proc-ps',
      processes: [{
        id: 'proc-ps',
        name: 'PowerShell',
        type: 'powershell',
        state: 'running',
        isForeground: true,
        sourceKind: 'local',
        sourceUri: null,
      }],
      attachments: [],
    }]
  });
}

describe('restore carries the session-manager id on local sessions', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    mockCreateSessionManager.mockClear();
    mockCreateSessionManager.mockResolvedValue({ sessionManagerId: 'sm-local-fresh' });
    mockSessionManagers.clear();
    desktopStore.cleanup();
    desktopStore.initialize();
  });

  it('sends createSession with the freshly created session-manager id', async () => {
    restoreLocalDesktop();
    await Promise.resolve();
    await Promise.resolve();

    const calls = sent('createSession');
    expect(calls.length).toBeGreaterThan(0);
    // The id, not merely the absence of a crash: without it the backend registers no alias
    // and every later lookup by session-manager id misses.
    expect(calls[0].sessionManagerId).toBe('sm-local-fresh');
    expect(calls[0].processId).toBe('proc-ps');
  });
});
