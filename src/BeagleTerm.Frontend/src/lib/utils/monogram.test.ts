import { describe, expect, it } from 'vitest';
import { monogram } from './monogram';

describe('monogram', () => {
  it.each([
    ['Desktop 1', 'D1'],
    ['web', 'WE'],
    ['data-migration-q4', 'DM'],
    ['nightly_build', 'NB'],
    ['  api   server ', 'AS'],
    ['x', 'X'],
    ['', '?'],
    ['   ', '?'],
    ['🚀 launch', '🚀L'],
    ['ünïcode', 'ÜN'],
    ['ßß', 'SS'],
    ['ﬁx web', 'FW']
  ])('%j → %j', (name, expected) => {
    expect(monogram(name)).toBe(expected);
  });
});
