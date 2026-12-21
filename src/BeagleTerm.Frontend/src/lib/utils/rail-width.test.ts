import { describe, it, expect } from 'vitest';
import { RAIL_DEFAULT_WIDTH, RAIL_MAX_WIDTH, RAIL_MIN_WORK_WIDTH, railCrowdsWork } from './rail-width';

describe('railCrowdsWork', () => {
  it('a phone-sized window is crowded by the default rail', () => {
    expect(railCrowdsWork(390, RAIL_DEFAULT_WIDTH)).toBe(true);
  });

  it('a desktop window is not', () => {
    expect(railCrowdsWork(1400, RAIL_DEFAULT_WIDTH)).toBe(false);
    expect(railCrowdsWork(820, RAIL_DEFAULT_WIDTH)).toBe(false);
  });

  it('the line is the rail plus the work\'s minimum', () => {
    expect(railCrowdsWork(RAIL_DEFAULT_WIDTH + RAIL_MIN_WORK_WIDTH, RAIL_DEFAULT_WIDTH)).toBe(false);
    expect(railCrowdsWork(RAIL_DEFAULT_WIDTH + RAIL_MIN_WORK_WIDTH - 1, RAIL_DEFAULT_WIDTH)).toBe(true);
  });

  it('a wider rail crowds a wider window', () => {
    expect(railCrowdsWork(800, RAIL_DEFAULT_WIDTH)).toBe(false);
    expect(railCrowdsWork(800, RAIL_MAX_WIDTH)).toBe(true);
  });

  it('an unmeasured window (0) is not crowded', () => {
    expect(railCrowdsWork(0, RAIL_DEFAULT_WIDTH)).toBe(false);
  });
});
