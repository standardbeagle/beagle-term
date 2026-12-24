import { describe, it, expect, vi, beforeEach } from 'vitest';

const { handlers } = vi.hoisted(() => ({ handlers: new Map<string, ((p: unknown) => void)[]>() }));
vi.mock('$lib/stores/messages', () => ({
  send: () => {},
  on: (type: string, h: (p: unknown) => void) => { handlers.set(type, [...(handlers.get(type) ?? []), h]); return () => {}; },
  onConnectionChange: () => () => {},
  getConnectionStatus: () => 'connected',
  discardQueued: () => {}
}));
const { startedAgain } = vi.hoisted(() => ({ startedAgain: vi.fn() }));
vi.mock('$lib/stores/process.svelte', () => ({ processStore: { startedAgain } }));

import { claudeRests, parseRest } from './claude-rests.svelte';

const tell = (payload: object, type = 'process:rest') => { for (const h of handlers.get(type) ?? []) h(payload); };

describe('threads the host stopped', () => {
  beforeEach(() => { claudeRests.forget('t'); startedAgain.mockClear(); });

  it('reads only the states it knows', () => {
    expect(parseRest(undefined)).toBeNull();
    expect(parseRest({ state: 'asleep' })).toBeNull();
    expect(parseRest({ state: 'resting', error: 'no' })).toEqual({ state: 'resting', error: 'no' });
  });

  it('follows a thread to rest and back', () => {
    tell({ processId: 't', state: 'resting', rest: { state: 'resting' } });
    expect(claudeRests.of('t')?.state).toBe('resting');
    tell({ processId: 't', state: 'waking', rest: { state: 'waking' } });
    expect(claudeRests.of('t')?.state).toBe('waking');
    tell({ processId: 't', state: 'started', held: true, rest: { state: 'waking' } });
    expect(startedAgain).toHaveBeenCalledWith('t');
    tell({ processId: 't', state: 'awake', rest: null });
    expect(claudeRests.of('t')).toBeNull();
    expect(claudeRests.takeUnread('t')).toBe(false);
  });

  it('remembers, once, that a thread started again without this window reading it', () => {
    tell({ processId: 't', state: 'started', held: false, rest: { state: 'waking' } });
    tell({ processId: 't', state: 'awake', rest: null });
    expect(claudeRests.takeUnread('t')).toBe(true);
    expect(claudeRests.takeUnread('t')).toBe(false);
  });

  it('forgets a rest whose daemon restarted', () => {
    tell({ processId: 't', state: 'resting', rest: { state: 'resting' } });
    tell({ processIds: ['t'], reason: 'daemon-restarted' }, 'process:interrupted');
    expect(claudeRests.of('t')).toBeNull();
  });
});
