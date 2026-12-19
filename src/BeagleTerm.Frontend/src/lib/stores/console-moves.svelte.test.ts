import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const tryRequest = vi.fn(async () => ({ ok: true, value: {} }));
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => tryRequest(...(a as [])) }));

import { consoleMoves, UNDO_MS } from './console-moves.svelte';

const stub = (id: string, seq?: number) => ({ daemonProcessId: id, consoleId: 'cli', name: id, place: { kind: 'dock' }, ...(seq ? { seq } : {}) });

beforeEach(() => {
  vi.useFakeTimers();
  consoleMoves._reset();
  tryRequest.mockClear();
});
afterEach(() => vi.useRealTimers());

describe('consoleMoves', () => {
  it('records the move with the daemon and keeps the stubs in the CLI order', () => {
    consoleMoves.record(stub('b', 5), () => {});
    consoleMoves.record(stub('a', 2), () => {});
    expect(consoleMoves.of('cli').map((s) => s.daemonProcessId)).toEqual(['a', 'b']);
    expect(tryRequest).toHaveBeenCalledWith('desktop:recordConsoleMove', expect.objectContaining({ daemonProcessId: 'b', seq: 5 }));
  });

  it('offers Undo for 10 seconds, for the last move only', () => {
    const undo = vi.fn();
    consoleMoves.record(stub('a'), undo);
    expect(consoleMoves.undoLast()).toBe(true);
    expect(undo).toHaveBeenCalledOnce();
    consoleMoves.record(stub('b'), undo);
    vi.advanceTimersByTime(UNDO_MS + 1);
    expect(consoleMoves.undoOffer).toBeNull();
    expect(consoleMoves.undoLast()).toBe(false);
  });

  it('keeps an ended stub until it is dismissed', () => {
    consoleMoves.record(stub('a'), () => {});
    consoleMoves.ended('a');
    expect(consoleMoves.of('cli')[0].endedAt).toBeTypeOf('number');
    consoleMoves.forget('a');
    expect(consoleMoves.of('cli')).toEqual([]);
    expect(tryRequest).toHaveBeenCalledWith('desktop:forgetConsoleMove', expect.objectContaining({ daemonProcessId: 'a' }));
  });
});
