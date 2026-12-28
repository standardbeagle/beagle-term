import { describe, it, expect } from 'vitest';
import { dayTime } from './formats.svelte';
import { earlyBuildTooltip, readEarlyBuild } from './early-build';

describe('a connection:earlyBuildAttached report', () => {
  it('names the host, the build and the end', () => {
    expect(readEarlyBuild({ connectionKey: 'me@box:22', build: 'a1b2c3d4e5f60718', until: 5 }))
      .toEqual({ key: 'me@box:22', early: { build: 'a1b2c3d4e5f60718', until: 5 } });
  });

  it('is ignored without a host, a build or an end', () => {
    for (const raw of [null, {}, { build: 'a', until: 5 }, { connectionKey: 'k', until: 5 }, { connectionKey: 'k', build: 'a' }])
      expect(readEarlyBuild(raw)).toBeUndefined();
  });

  it('says which build runs and until when', () => {
    const until = Date.UTC(2026, 11, 28, 12);
    const now = Date.UTC(2026, 11, 25, 12);
    const words = earlyBuildTooltip({ build: 'a1b2c3d4e5f60718', until }, now);
    expect(words).toContain('early build');
    expect(words).toContain('(a1b2c3d4)');
    expect(words).toContain(dayTime(until, now));
  });
});
