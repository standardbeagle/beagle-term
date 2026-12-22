import { describe, expect, it } from 'vitest';
import { ringMotionWords } from './ring-motion';

describe('ringMotionWords', () => {
  it('says nothing for a live turn in the full tier: it turns, as it should', () => {
    expect(ringMotionWords({ state: 'working', tier: 'full', reasons: [] })).toBeUndefined();
  });

  it('says why a working ring is still, with the host reasons and where to change it', () => {
    expect(ringMotionWords({ state: 'working', tier: 'static', reasons: ['battery 20%'] }))
      .toBe('Still: battery 20% (Settings › Appearance › Motion)');
    expect(ringMotionWords({ state: 'working', tier: 'calm', reasons: ['on battery', 'remote desktop'] }))
      .toBe('Lit, not moving: on battery, remote desktop (Settings › Appearance › Motion)');
    expect(ringMotionWords({ state: 'working', tier: 'static', reasons: ['never animate'] }))
      .toBe('Still: never animate (Settings › Appearance › Motion)');
  });

  it('says why background work turns slowly', () => {
    expect(ringMotionWords({ state: 'working', background: true, tier: 'full', reasons: [] }))
      .toBe('Turning slowly: its turn is over, its own background work still runs');
  });

  it('says nothing for a state that has its own look', () => {
    for (const state of ['ready', 'stalled', 'needs-input', 'disconnected'] as const) {
      expect(ringMotionWords({ state, tier: 'static', reasons: ['machine busy'] })).toBeUndefined();
    }
  });
});
