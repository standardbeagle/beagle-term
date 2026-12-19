import { describe, it, expect } from 'vitest';
import { handOffMedia, takeMediaHandoff, HANDOFF_TTL_MS } from './media-handoff';

describe('a media position handed from the overlay to a panel', () => {
  it('is taken once, by the same path', () => {
    handOffMedia('/srv/a.mp4', { time: 42.5, playing: true }, 1000);
    expect(takeMediaHandoff('/srv/b.mp4', 1001)).toBeUndefined();
    expect(takeMediaHandoff('/srv/a.mp4', 1001)).toEqual({ time: 42.5, playing: true });
    expect(takeMediaHandoff('/srv/a.mp4', 1002)).toBeUndefined();
  });

  it('goes stale: a viewer opened long after is not resumed from it', () => {
    handOffMedia('/srv/a.mp4', { time: 10, playing: false }, 1000);
    expect(takeMediaHandoff('/srv/a.mp4', 1000 + HANDOFF_TTL_MS + 1)).toBeUndefined();
  });

  it('leaves nothing for a player that was at the start and paused, and reads a non-time as the start', () => {
    handOffMedia('/srv/a.mp4', { time: 0, playing: false }, 1000);
    expect(takeMediaHandoff('/srv/a.mp4', 1001)).toBeUndefined();
    handOffMedia('/srv/a.mp4', { time: Number.NaN, playing: true }, 1000);
    expect(takeMediaHandoff('/srv/a.mp4', 1001)).toEqual({ time: 0, playing: true });
  });
});
