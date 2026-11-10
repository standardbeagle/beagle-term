import { afterEach, describe, expect, it, vi } from 'vitest';
import { CHIME_MIN_GAP_MS, playAttentionChime } from './attention-sound';

describe('playAttentionChime', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('plays once for a burst and again after the gap', () => {
    const create = vi.fn(() => {
      throw new Error('stop after counting');
    });
    class Ctx {
      state = 'running';
      currentTime = 0;
      createOscillator = create;
    }
    vi.stubGlobal('AudioContext', Ctx);
    playAttentionChime(10_000);
    playAttentionChime(10_000 + 100);
    playAttentionChime(10_000 + CHIME_MIN_GAP_MS - 1);
    expect(create).toHaveBeenCalledTimes(1);
    playAttentionChime(10_000 + CHIME_MIN_GAP_MS);
    expect(create).toHaveBeenCalledTimes(2);
  });
});
