import { describe, it, expect } from 'vitest';
import {
  applyLiveUpgrade, visibleUpgrade, shortBuild, upgradeLabel, upgradeTooltip, UPGRADED_SETTLE_MS, UPGRADING_CAP_MS
} from './live-upgrade';

describe('a connection:liveUpgrade report', () => {
  it('upgrading and upgraded become a status on that host, with the version change', () => {
    expect(applyLiveUpgrade({ connectionKey: 'me@box:22', phase: 'upgrading', fromVersion: '1.0', toVersion: '1.1' }, 5))
      .toEqual({ key: 'me@box:22', status: { phase: 'upgrading', fromVersion: '1.0', toVersion: '1.1', since: 5 } });
    expect(applyLiveUpgrade({ connectionKey: 'local', phase: 'upgraded' }, 9))
      .toEqual({ key: 'local', status: { phase: 'upgraded', since: 9 } });
  });

  it('a failure clears the status: its words travel the error path, not the badge', () => {
    expect(applyLiveUpgrade({ connectionKey: 'me@box:22', phase: 'failed', detail: 'x' }, 1))
      .toEqual({ key: 'me@box:22', status: null });
  });

  it('is ignored when it names no host', () => {
    expect(applyLiveUpgrade({ phase: 'upgrading' }, 1)).toBeUndefined();
    expect(applyLiveUpgrade(null, 1)).toBeUndefined();
  });
});

describe('what the badge shows', () => {
  it('"upgraded" settles back to the plain tag after a few seconds', () => {
    const s = { phase: 'upgraded' as const, since: 1000 };
    expect(visibleUpgrade(s, 1000 + UPGRADED_SETTLE_MS - 1)).toBe(s);
    expect(visibleUpgrade(s, 1000 + UPGRADED_SETTLE_MS)).toBeNull();
  });

  it('"upgrading" that never hears back is dropped, never a spinner forever', () => {
    const s = { phase: 'upgrading' as const, since: 0 };
    expect(visibleUpgrade(s, UPGRADING_CAP_MS - 1)).toBe(s);
    expect(visibleUpgrade(s, UPGRADING_CAP_MS)).toBeNull();
  });

  it('words: the label and a tooltip with the version change', () => {
    const up = { phase: 'upgrading' as const, fromVersion: 'a1b2c3d4e5f60718', toVersion: '0.9.3+abcdef0123456', since: 0 };
    expect(upgradeLabel(up)).toBe('upgrading');
    expect(upgradeTooltip(up)).toBe('Upgrading the session server live (a1b2c3d4 → 0.9.3+abcdef01); everything keeps running');
    expect(upgradeTooltip({ phase: 'upgraded', since: 0 })).toBe('Session server upgraded live (unknown → unknown); nothing was interrupted');
    expect(shortBuild('1.2.3')).toBe('1.2.3');
  });
});
