import { beforeEach, describe, expect, it, vi } from 'vitest';
import { unsentLines } from './unsent-lines';

beforeEach(() => unsentLines._reset());

describe('lines submitted and not sent', () => {
  it('takes back the newest of that process, once, and tells its holder inside the call', () => {
    const [first, second, other] = [vi.fn(), vi.fn(), vi.fn()];
    const a = unsentLines.open('p1', first);
    const b = unsentLines.open('p1', second);
    unsentLines.open('p2', other);
    expect(unsentLines.withdrawNewest('p1')).toBe(true);
    expect([a.withdrawn, b.withdrawn]).toEqual([false, true]);
    expect(second).toHaveBeenCalledTimes(1);
    expect(unsentLines.withdrawNewest('p1')).toBe(true);
    expect(first).toHaveBeenCalledTimes(1);
    expect(unsentLines.withdrawNewest('p1')).toBe(false);
    expect(other).not.toHaveBeenCalled();
  });

  it('has nothing to take back once a line was sent', () => {
    const told = vi.fn();
    const a = unsentLines.open('p1', told);
    a.close();
    a.close();
    expect(unsentLines.withdrawNewest('p1')).toBe(false);
    expect(told).not.toHaveBeenCalled();
    expect(a.withdrawn).toBe(false);
  });
});
