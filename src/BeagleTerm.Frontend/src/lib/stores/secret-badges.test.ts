import { describe, it, expect, beforeEach } from 'vitest';
import { secretBadges } from './secret-badges.svelte';

describe('secretBadges (SPEC §8.2)', () => {
  beforeEach(() => secretBadges.reset());

  it('keeps the names a spawn or attach reported, per process', () => {
    secretBadges.record({ processId: 'p1', secretNames: ['OPENAI_API_KEY', 'GITHUB_TOKEN'] });
    secretBadges.record({ processId: 'p2' });
    expect(secretBadges.namesFor('p1')).toEqual(['OPENAI_API_KEY', 'GITHUB_TOKEN']);
    expect(secretBadges.namesFor('p2')).toEqual([]);
    expect(secretBadges.namesFor(null)).toEqual([]);
  });

  it('an attach that reports none clears the badge; junk is ignored', () => {
    secretBadges.record({ processId: 'p1', secretNames: ['A'] });
    secretBadges.record({ processId: 'p1', secretNames: [] });
    secretBadges.record({ secretNames: ['B'] });
    secretBadges.record(null);
    expect(secretBadges.namesFor('p1')).toEqual([]);
  });
});
