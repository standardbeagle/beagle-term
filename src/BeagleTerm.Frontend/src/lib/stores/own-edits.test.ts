import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createOwnEdits, ECHO_WAIT_MS, editKeys } from './own-edits';

const at = (rev: number, instance = 'i') => ({ instance, rev });

describe('own edits', () => {
  beforeEach(() => { vi.useFakeTimers(); });
  afterEach(() => { vi.useRealTimers(); });

  it('holds a thing from the edit until rows newer than its echo', () => {
    const e = createOwnEdits();
    expect(e.mayApply('k', at(1))).toBe(true);
    e.sent('1', ['k']);
    expect(e.mayApply('k', at(2))).toBe(false);
    expect(e.mayApply('other', at(2))).toBe(true);
    e.answered('1', true);
    e.echoed('1', at(3));
    expect(e.mayApply('k', at(2))).toBe(false);
    expect(e.mayApply('k', at(4))).toBe(true);
  });

  it('two edits in a row: the first one\'s echo does not let go of the second', () => {
    const e = createOwnEdits();
    e.sent('dock', ['k']);
    e.sent('undock', ['k']);
    e.echoed('dock', at(3));
    expect(e.mayApply('k', at(4))).toBe(false);
    e.echoed('undock', at(5));
    expect([e.mayApply('k', at(4)), e.mayApply('k', at(6))]).toEqual([false, true]);
  });

  it('an edit that failed lets go, and what it held back is asked for again', () => {
    const e = createOwnEdits(); const ask = vi.fn(); e.whenHeldBack(ask);
    e.sent('1', ['k']);
    e.answered('1', false);
    expect(ask).not.toHaveBeenCalled();
    e.sent('2', ['k']);
    e.mayApply('k', at(1));
    e.answered('2', false);
    expect(ask).toHaveBeenCalledTimes(1);
    expect(e.mayApply('k', at(1))).toBe(true);
  });

  it('an edit nobody announces lets go after a while', () => {
    const e = createOwnEdits();
    e.sent('1', ['k']);
    e.answered('1', true);
    vi.advanceTimersByTime(ECHO_WAIT_MS - 1);
    expect(e.mayApply('k', at(9))).toBe(false);
    vi.advanceTimersByTime(1);
    expect(e.mayApply('k', at(9))).toBe(true);
  });

  it('a restarted daemon counts its revisions from the start', () => {
    const e = createOwnEdits();
    e.sent('1', ['k']); e.echoed('1', at(50));
    expect(e.mayApply('k', at(2, 'restarted'))).toBe(true);
  });

  it('names what each edit is about', () => {
    expect(editKeys('desktop:setPlacement', { processId: 'p' })).toEqual(['process:p']);
    expect(editKeys('desktop:addProcess', { process: { id: 'p' } })).toEqual(['process:p']);
    expect(editKeys('desktop:rename', { id: 'd' })).toEqual(['name:d']);
    expect(editKeys('desktop:updateProcess', { processId: 'p' })).toEqual([]);
  });
});
