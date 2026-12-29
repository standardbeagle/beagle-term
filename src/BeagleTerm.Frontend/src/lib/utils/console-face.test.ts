import { describe, it, expect } from 'vitest';
import { consoleBadge } from './console-face';

describe('consoleBadge: what the console\'s icon adds to its sign', () => {
  it('says nothing at rest', () => {
    for (const state of ['shell', 'idle', 'done', 'pending', null, undefined] as const) expect(consoleBadge(state)).toBeNull();
  });
  it('draws every kind of work as the one still ring', () => {
    for (const state of ['working', 'running', 'background'] as const) expect(consoleBadge(state)).toBe('working');
  });
  it('says connecting, or not connected, over work and rest, never over what needs the user or is gone', () => {
    expect(consoleBadge('shell', 'connecting')).toBe('pending');
    expect(consoleBadge('working', 'connecting')).toBe('pending');
    expect(consoleBadge('shell', 'failed')).toBe('off');
    expect(consoleBadge('working', 'failed')).toBe('off');
    for (const state of ['needs', 'off', 'exit', 'fail', 'stalled', 'unv'] as const) for (const link of ['connecting', 'failed'] as const) expect(consoleBadge(state, link)).toBe(state);
  });
});
