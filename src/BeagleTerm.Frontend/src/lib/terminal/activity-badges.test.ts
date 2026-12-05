import { describe, it, expect } from 'vitest';
import {
  MAX_BADGES,
  MAX_BADGE_VALUE,
  badgeText,
  badgeTitle,
  desktopBadges,
  readBadges,
  sameBadges
} from './activity-badges';

describe('readBadges re-checks what the daemon sent', () => {
  it('keeps key, value and action in order', () => {
    expect(readBadges([
      { key: 'proxy', value: ':3000', action: 'open-proxy' },
      { key: 'errors', value: '2' }
    ])).toEqual([
      { key: 'proxy', value: ':3000', action: 'open-proxy' },
      { key: 'errors', value: '2' }
    ]);
  });

  it('is undefined for nothing, a non-array or only junk', () => {
    expect(readBadges(undefined)).toBeUndefined();
    expect(readBadges({ key: 'a', value: 'b' })).toBeUndefined();
    expect(readBadges([])).toBeUndefined();
    expect(readBadges([null, 3, { key: '1bad', value: 'x' }, { key: 'k', value: 7 }])).toBeUndefined();
  });

  it('strips control, bidi and markup characters, and cuts the value', () => {
    const [b] = readBadges([{ key: 'k', value: '<b>\u0007bo\u202eld</b>`x`' + 'y'.repeat(100) }])!;
    expect(b.value).not.toMatch(/[<>`\u0007\u202e]/);
    expect(b.value.startsWith('bbold/bx')).toBe(true);
    expect(b.value.length).toBe(MAX_BADGE_VALUE);
  });

  it('holds at most four, drops a repeated key, and ignores a malformed action', () => {
    const many = Array.from({ length: 9 }, (_, i) => ({ key: `k${i}`, value: String(i) }));
    expect(readBadges(many)).toHaveLength(MAX_BADGES);
    expect(readBadges([{ key: 'a', value: '1' }, { key: 'a', value: '2' }])).toEqual([{ key: 'a', value: '1' }]);
    expect(readBadges([{ key: 'a', value: '1', action: 'rm -rf /' }])).toEqual([{ key: 'a', value: '1' }]);
  });
});

describe('badge text', () => {
  it('shows key=value and says what a click does', () => {
    expect(badgeText({ key: 'proxy', value: ':3000' })).toBe('proxy=:3000');
    expect(badgeTitle({ key: 'proxy', value: ':3000' })).toBe('proxy=:3000');
    expect(badgeTitle({ key: 'proxy', value: ':3000', action: 'open' })).toBe('proxy=:3000 — click: open');
  });

  it('compares lists by content and order', () => {
    const a = [{ key: 'a', value: '1' }, { key: 'b', value: '2', action: 'x' }];
    expect(sameBadges(a, a.map((x) => ({ ...x })))).toBe(true);
    expect(sameBadges(a, [...a].reverse())).toBe(false);
    expect(sameBadges(undefined, undefined)).toBe(true);
    expect(sameBadges(a, undefined)).toBe(false);
  });
});

describe('desktopBadges gathers a row\'s badges from its live processes', () => {
  const byId: Record<string, { key: string; value: string; action?: string }[]> = {
    d1: [{ key: 'proxy', value: ':3000', action: 'open' }],
    d2: [{ key: 'errors', value: '2' }, { key: 'web', value: 'ok' }, { key: 'api', value: 'down' }, { key: 'db', value: 'up' }]
  };

  it('owns each badge by its daemon process and session manager, in desktop order, capped', () => {
    const got = desktopBadges(
      [
        { id: 'p1', daemonProcessId: 'd1', sessionManagerId: 'sm-a' },
        { id: 'p2', daemonProcessId: 'd2' }
      ],
      (id) => byId[id]
    );
    expect(got).toHaveLength(MAX_BADGES);
    expect(got[0]).toEqual({ key: 'proxy', value: ':3000', action: 'open', processId: 'd1', sessionManagerId: 'sm-a' });
    expect(got[1]).toEqual({ key: 'errors', value: '2', processId: 'd2' });
  });

  it('skips an exited process', () => {
    expect(desktopBadges([{ id: 'p1', daemonProcessId: 'd1', state: 'exited' }], (id) => byId[id])).toEqual([]);
  });
});
