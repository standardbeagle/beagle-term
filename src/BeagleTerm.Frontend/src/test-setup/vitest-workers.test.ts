import { describe, it, expect } from 'vitest';
import { vitestMaxWorkers } from './vitest-workers';

describe('vitestMaxWorkers', () => {
  it('a fleet booking is the limit, whatever the machine has', () => {
    expect(vitestMaxWorkers('1', 32)).toBe(1);
    expect(vitestMaxWorkers('2', 32)).toBe(2);
  });

  it('without a booking, the cgroup-aware parallelism decides', () => {
    expect(vitestMaxWorkers(undefined, 2)).toBe(2);
    expect(vitestMaxWorkers(undefined, 1)).toBe(1);
  });

  it('never more than the cap, never fewer than one', () => {
    expect(vitestMaxWorkers('16', 32)).toBe(4);
    expect(vitestMaxWorkers(undefined, 32)).toBe(4);
    expect(vitestMaxWorkers(undefined, 0)).toBe(1);
  });

  it('a booking that is not a count is ignored, not read as zero', () => {
    expect(vitestMaxWorkers('', 3)).toBe(3);
    expect(vitestMaxWorkers('abc', 3)).toBe(3);
    expect(vitestMaxWorkers('0', 3)).toBe(3);
    expect(vitestMaxWorkers('1.5', 3)).toBe(1);
  });
});
