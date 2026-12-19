import { describe, expect, it, vi } from 'vitest';
vi.mock('./rpc', () => ({ tryRequest: vi.fn() }));
vi.mock('./messages', () => ({ on: vi.fn(() => () => {}), send: vi.fn(), onConnectionChange: vi.fn(), discardQueued: vi.fn() }));
vi.mock('./console.svelte', () => ({ consoleStore: {} }));
vi.mock('./console-ui.svelte', () => ({ consoleUi: {} }));
vi.mock('./console-moves.svelte', () => ({ consoleMoves: {} }));
import { agoText, restoredAction, STILL_RUN_AFTER_MS } from './console-dispatch.svelte';

describe('restored rows', () => {
  const now = Date.parse('2026-12-19T12:00:00Z');
  it('runs a fresh waiting row, asks before an old one, and leaves an expired lease to the user', () => {
    expect(restoredAction({ state: 'waiting', createdAt: new Date(now - 60_000).toISOString() }, now)).toBe('run');
    expect(restoredAction({ state: 'waiting', createdAt: new Date(now - STILL_RUN_AFTER_MS - 1).toISOString() }, now)).toBe('ask');
    expect(restoredAction({ state: 'unknown', createdAt: new Date(now).toISOString() }, now)).toBe('unknown');
    expect(restoredAction({ state: 'started', createdAt: new Date(now).toISOString() }, now)).toBe('none');
  });
  it('says how long ago', () => {
    expect(agoText(now - 14 * 60_000, now)).toBe('14 min ago');
    expect(agoText(now - 2 * 3600_000, now)).toBe('2h ago');
  });
});
