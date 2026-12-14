import { describe, it, expect, vi, beforeEach } from 'vitest';

const handlers = new Map<string, (p: unknown) => void>();
vi.mock('./messages', () => ({
  send: vi.fn(),
  on: vi.fn((type: string, h: (p: unknown) => void) => { handlers.set(type, h); return () => handlers.delete(type); }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));
const tryRequest = vi.fn();
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => tryRequest(...a) }));

import { chatPlaces } from './chat-places.svelte';

const wire = { cwd: '/w/shop', root: '/w/shop', project: 'shop', branch: 'main', isLinkedWorktree: false, detached: false, git: null };

beforeEach(() => {
  chatPlaces.reset();
  chatPlaces.stop();
  handlers.clear();
  chatPlaces.start();
  tryRequest.mockReset();
});

describe('the places the daemon reports for agent chats (§6.3)', () => {
  it('records them from ACP and /claude deliveries, keyed by the chat\'s daemon id', () => {
    handlers.get('acp:attached')!({ sessionId: 's1', place: wire });
    handlers.get('process:spawned')!({ processId: 'p1', place: { ...wire, branch: 'dev' } });
    expect(chatPlaces.get('s1')?.branch).toBe('main');
    expect(chatPlaces.get('p1')?.branch).toBe('dev');
    expect(chatPlaces.get(null)).toBeNull();
  });

  it('ignores a delivery with no place (a PTY spawn, a synthesized created)', () => {
    handlers.get('process:spawned')!({ processId: 'pty1' });
    handlers.get('acp:created')!({ sessionId: 's2', place: null });
    expect(chatPlaces.get('pty1')).toBeNull();
    expect(chatPlaces.get('s2')).toBeNull();
  });

  it('takes the latest push', () => {
    handlers.get('acp:created')!({ sessionId: 's1', place: wire });
    handlers.get('acp:placeChanged')!({ sessionId: 's1', place: { ...wire, git: { dirty: 2, untracked: 0, ahead: null, behind: null } } });
    expect(chatPlaces.get('s1')?.git?.dirty).toBe(2);
  });

  it('refreshes through the request of the surface it was heard on', async () => {
    handlers.get('acp:attached')!({ sessionId: 's1', place: wire });
    handlers.get('process:attached')!({ processId: 'p1', place: wire });
    tryRequest.mockResolvedValue({ ok: true, value: { place: { ...wire, branch: 'next' } } });

    expect(await chatPlaces.refresh('s1')).toBe(true);
    expect(tryRequest).toHaveBeenLastCalledWith('acp:place', { sessionId: 's1' }, expect.anything());
    expect(await chatPlaces.refresh('p1', 'sm-1')).toBe(true);
    expect(tryRequest).toHaveBeenLastCalledWith('process:place', { processId: 'p1', sessionManagerId: 'sm-1' }, expect.anything());
    expect(chatPlaces.get('p1')?.branch).toBe('next');

    // Never heard of: nothing to ask.
    expect(await chatPlaces.refresh('nobody')).toBe(false);
  });

  it('keeps the last place when a refresh fails', async () => {
    handlers.get('acp:attached')!({ sessionId: 's1', place: wire });
    tryRequest.mockResolvedValue({ ok: false, error: { message: 'x' } });
    expect(await chatPlaces.refresh('s1')).toBe(false);
    expect(chatPlaces.get('s1')?.branch).toBe('main');
  });
});
