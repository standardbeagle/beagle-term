import { describe, it, expect, vi, beforeEach } from 'vitest';

const handlers = new Map<string, Set<(payload: unknown) => void>>();

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));

import { send } from '$lib/stores/messages';
import { queryBashModeStatus } from './bash-mode-status';

const mockSend = send as ReturnType<typeof vi.fn>;

function emit(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

function requestFor(sessionId: string): { correlationId: string } {
  const call = mockSend.mock.calls.find((c: unknown[]) =>
    c[0] === 'bashMode:status' && (c[1] as { sessionId: string }).sessionId === sessionId);
  return call![1] as { correlationId: string };
}

describe('queryBashModeStatus', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
  });

  it('settles each session on ITS reply, never on another tab\'s', async () => {
    const a = queryBashModeStatus('sess-a');
    const b = queryBashModeStatus('sess-b');

    // B's failure arrives first, then A's success — the old broadcast let the last one win on both.
    emit('bashMode:status:result', {
      correlationId: requestFor('sess-b').correlationId, loaded: false, error: 'module missing', sessionId: 'sess-b'
    });
    emit('bashMode:status:result', {
      correlationId: requestFor('sess-a').correlationId, loaded: true, error: null, sessionId: 'sess-a'
    });

    await expect(a).resolves.toEqual({ loaded: true, error: null });
    await expect(b).resolves.toEqual({ loaded: false, error: 'module missing' });
  });

  it('ignores an id-less broadcast', async () => {
    const a = queryBashModeStatus('sess-a');
    emit('bashMode:status:result', { loaded: false, error: 'not ours' });
    emit('bashMode:status:result', { correlationId: requestFor('sess-a').correlationId, loaded: true });
    await expect(a).resolves.toEqual({ loaded: true, error: null });
  });

  it('reads a session the GUI cannot answer for as unknown, not as a load failure', async () => {
    const a = queryBashModeStatus('sess-remote');
    emit('bashMode:status:error', { correlationId: requestFor('sess-remote').correlationId, error: 'No session available' });
    await expect(a).resolves.toBeNull();
  });
});
