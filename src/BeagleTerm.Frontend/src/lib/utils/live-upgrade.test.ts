import { describe, it, expect } from 'vitest';
import {
  applyLiveUpgrade, visibleUpgrade, shortBuild, upgradeLabel, upgradeTooltip, settleAfterMs, UPGRADED_SETTLE_MS, UPGRADING_CAP_MS,
  PENDING_CAP_MS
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

describe('an upgrade waiting for a save', () => {
  const status = applyLiveUpgrade({ connectionKey: 'local', phase: 'waitingForSave', detail: 'the disk is full', fromVersion: '1.0', toVersion: '1.1' }, 3)!.status!;

  it('says so on that host, names the reason, and that it runs by itself', () => {
    expect(upgradeLabel(status)).toBe('upgrade waiting');
    expect(upgradeTooltip(status)).toContain('the disk is full');
    expect(upgradeTooltip(status)).toContain('runs by itself once that is saved');
  });

  it('stays for as long as the backend goes on saying it', () => {
    expect(visibleUpgrade(status, 3 + PENDING_CAP_MS - 1)).toBe(status);
    expect(settleAfterMs(status)).toBe(PENDING_CAP_MS);
  });
});

describe('an upgrade waiting for agent chats', () => {
  it('is a pending status on that host, naming what it waits for, and keeps the key Upgrade now sends', () => {
    expect(applyLiveUpgrade({ connectionKey: 'local', phase: 'pending', detail: 'waiting for 1 chat', fromVersion: '1.0', toVersion: '1.1' }, 3))
      .toEqual({ key: 'local', status: { phase: 'pending', connectionKey: 'local', detail: 'waiting for 1 chat', fromVersion: '1.0', toVersion: '1.1', since: 3 } });
  });

  it('says "upgrade pending", explains itself, and outlasts the daemon\'s 30-minute question', () => {
    const s = { phase: 'pending' as const, connectionKey: 'local', detail: 'waiting for 2 chats', since: 0 };
    expect(upgradeLabel(s)).toBe('upgrade pending');
    expect(upgradeTooltip(s)).toContain('waiting for 2 chats to finish their turn');
    expect(settleAfterMs(s)).toBe(PENDING_CAP_MS);
    expect(PENDING_CAP_MS).toBeGreaterThan(30 * 60_000);
    expect(visibleUpgrade(s, PENDING_CAP_MS - 1)).toBe(s);
    expect(visibleUpgrade(s, PENDING_CAP_MS)).toBeNull();
  });
});
