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

  it('follows an item that moved again: the record names the desktop it is on now, once, with no undo of its own', () => {
    consoleMoves.record({ ...stub('a', 3), place: { kind: 'desktop', desktopId: 'B', desktopName: 'B' } }, () => {});
    consoleMoves.dismissOffer();
    tryRequest.mockClear();
    consoleMoves.follow('a', 'B', 'B');
    expect(tryRequest).not.toHaveBeenCalled();
    consoleMoves.follow('a', 'C', 'Third');
    consoleMoves.follow('a', 'C', 'Third');
    expect(consoleMoves.of('cli')[0].place).toEqual({ kind: 'desktop', desktopId: 'C', desktopName: 'Third' });
    expect(tryRequest).toHaveBeenCalledOnce();
    expect(tryRequest).toHaveBeenCalledWith('desktop:recordConsoleMove', expect.objectContaining({ daemonProcessId: 'a', seq: 3, place: { kind: 'desktop', desktopId: 'C' } }));
    expect(consoleMoves.undoOffer).toBeNull();
    consoleMoves.follow('gone', 'C');
    expect(consoleMoves.of('cli')).toHaveLength(1);
  });

  it("follows every console's items, also one whose own desktop is closed, and not those beside their console", () => {
    consoleMoves.record({ ...stub('a'), consoleId: 'cli-closed', place: { kind: 'desktop', desktopId: 'B' } }, () => {});
    consoleMoves.record(stub('b'), () => {});
    consoleMoves.record(stub('hidden'), () => {});
    const desktops = [{ id: 'A', name: 'A', processes: [{ id: 'cli' }, { id: 'tile-b' }] }, { id: 'C', name: 'Third', processes: [{ id: 'tile-a' }] }];
    const on: Record<string, string> = { a: 'C', b: 'A' };
    consoleMoves.followTerminals(desktops, (id) => (on[id] ? { desktopId: on[id] } : undefined));
    expect(consoleMoves.of('cli-closed')[0].place).toEqual({ kind: 'desktop', desktopId: 'C', desktopName: 'Third' });
    expect(consoleMoves.of('cli').map((s) => s.place)).toEqual([{ kind: 'dock' }, { kind: 'dock' }]);
  });

  it('drops an item when it ends: the record goes here and on the daemon, and its undo with it', () => {
    consoleMoves.record(stub('a'), () => {});
    consoleMoves.ended('a');
    expect(consoleMoves.of('cli')).toEqual([]);
    expect(consoleMoves.undoOffer).toBeNull();
    expect(tryRequest).toHaveBeenCalledWith('desktop:forgetConsoleMove', expect.objectContaining({ daemonProcessId: 'a' }));
  });
});
