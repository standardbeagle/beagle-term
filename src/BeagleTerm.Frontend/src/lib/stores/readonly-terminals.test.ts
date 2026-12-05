import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const handlers = vi.hoisted(() => new Map<string, (p: unknown) => void>());
vi.mock('./messages', () => ({
  on: vi.fn((type: string, h: (p: unknown) => void) => { handlers.set(type, h); return () => handlers.delete(type); }),
  send: vi.fn(),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));

import { readonlyTerminals } from './readonly-terminals.svelte';
import { isReadonlyRow, READONLY_HINT_MS, READONLY_TAG, readonlyLostText } from '$lib/utils/readonly-terminal';

const emit = (type: string, payload: unknown) => handlers.get(type)?.(payload);

describe('read-only terminals', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    readonlyTerminals.reset();
  });
  afterEach(() => vi.useRealTimers());

  it('takes the daemon\'s word from process:activity: read-only, then feed ended, and never back', () => {
    emit('process:activity', { processId: 'p-shell', state: 'idle' });
    expect(readonlyTerminals.stateOf('p-shell')).toBeUndefined();

    emit('process:activity', { processId: 'p-web', state: 'working', readonly: true });
    expect(readonlyTerminals.stateOf('p-web')).toBe('live');

    emit('process:activity', { processId: 'p-web', state: 'idle', readonly: true, ended: true, evidence: 'feed ended' });
    expect(readonlyTerminals.stateOf('p-web')).toBe('ended');

    // A late, older notification does not revive an ended feed.
    emit('process:activity', { processId: 'p-web', state: 'working', readonly: true });
    readonlyTerminals.note('p-web');
    expect(readonlyTerminals.stateOf('p-web')).toBe('ended');

    emit('process:exited', { processId: 'p-web' });
    expect(readonlyTerminals.stateOf('p-web')).toBeUndefined();
  });

  it('swallows every byte for a read-only terminal, and only keys the user typed raise the hint', () => {
    readonlyTerminals.note('p-web');
    // xterm answering a terminal query in the feed: swallowed, no hint.
    expect(readonlyTerminals.swallowInput('p-web', false)).toBe(true);
    expect(readonlyTerminals.hinting('p-web')).toBe(false);

    expect(readonlyTerminals.swallowInput('p-web', true)).toBe(true);
    expect(readonlyTerminals.hinting('p-web')).toBe(true);

    // Any other terminal's input goes through untouched, and raises nothing.
    expect(readonlyTerminals.swallowInput('p-shell', true)).toBe(false);
    expect(readonlyTerminals.hinting('p-shell')).toBe(false);
  });

  it('shows ONE hint while keys keep coming, and takes it down once they stop', () => {
    readonlyTerminals.note('p-web');
    for (let i = 0; i < 20; i++) {
      readonlyTerminals.swallowInput('p-web', true);
      vi.advanceTimersByTime(READONLY_HINT_MS / 2);
      expect(readonlyTerminals.hinting('p-web')).toBe(true);
    }
    vi.advanceTimersByTime(READONLY_HINT_MS);
    expect(readonlyTerminals.hinting('p-web')).toBe(false);
  });

  it('a row is read-only only by the daemon\'s reserved tag', () => {
    expect(isReadonlyRow([READONLY_TAG])).toBe(true);
    expect(isReadonlyRow(['team:dev', READONLY_TAG])).toBe(true);
    expect(isReadonlyRow(['readonly'])).toBe(false);
    expect(isReadonlyRow(null)).toBe(false);
    expect(isReadonlyRow('beagle:readonly')).toBe(false);
    expect(readonlyLostText('web')).toBe('feed ended with the daemon restart — web');
  });
});
