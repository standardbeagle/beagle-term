import { describe, it, expect } from 'vitest';
import { NAME_MIN_CH, planColumns, planTokens, planWidth, shortDate, touchGutterExtraCh, type ColumnNeeds } from './column-plan';

// A home directory as `ls -l` sees it: long names, four row actions, owner and mode.
const NEEDS: ColumnNeeds = { name: 41, act: 25, size: 7, date: 14, dateShort: 8, perms: 12, owner: 14 };

describe('planColumns', () => {
  it('unmeasured keeps the full layout', () => {
    expect(planTokens(planColumns(null, NEEDS))).toBe('name actions size date mode owner');
  });

  it('a wide tile keeps every column', () => {
    expect(planTokens(planColumns(200, NEEDS))).toBe('name actions size date mode owner');
  });

  it('gives columns up in order — owner, inline actions, mode, full date, size, date — and never the name', () => {
    const seen: string[] = [];
    for (let ch = 140; ch >= 20; ch--) {
      const t = planTokens(planColumns(ch, NEEDS));
      if (seen[seen.length - 1] !== t) seen.push(t);
    }
    expect(seen).toEqual([
      'name actions size date mode owner',
      'name actions size date mode',
      'name menu size date mode',
      'name menu size date',
      'name menu size date-short',
      'name menu date-short',
      'name menu'
    ]);
  });

  it('keeps the name at its floor whenever anything else is still shown', () => {
    for (let ch = 31; ch <= 140; ch++) {
      const plan = planColumns(ch, NEEDS);
      expect(plan.nameMin).toBe(NAME_MIN_CH);
      if (planTokens(plan) !== 'name menu') expect(planWidth(plan, NEEDS)).toBeLessThanOrEqual(ch);
    }
  });

  it('a ~620px tile (≈77ch) keeps size, date and mode but folds the actions into ⋯', () => {
    expect(planTokens(planColumns(77, NEEDS))).toBe('name menu size date mode');
  });

  it('a dock card (≈47ch) keeps the name readable with a short date', () => {
    const plan = planColumns(47, NEEDS);
    expect(planTokens(plan)).toBe('name menu size date-short');
    expect(plan.nameMin).toBe(NAME_MIN_CH);
  });

  it('short names need no more than their own width', () => {
    const plan = planColumns(80, { ...NEEDS, name: 9 });
    expect(plan.nameMin).toBe(9);
    expect(planTokens(plan)).toBe('name actions size date mode');
  });

  it('past the last step the name shrinks rather than overflow the row', () => {
    const plan = planColumns(25, NEEDS);
    expect(planWidth(plan, NEEDS)).toBeLessThanOrEqual(25);
    expect(plan.nameMin).toBeGreaterThanOrEqual(6);
  });

  it('columns the listing has no data for are never planned', () => {
    expect(planTokens(planColumns(200, { ...NEEDS, perms: 0, owner: 0 }))).toBe('name actions size date');
  });
});

describe('shortDate', () => {
  const NOW = new Date(2026, 11, 6, 16, 18).getTime();
  const ago = (ms: number) => NOW - ms;
  it('is relative while recent', () => {
    expect(shortDate(ago(10_000), NOW)).toBe('now');
    expect(shortDate(ago(12 * 60_000), NOW)).toBe('12m');
    expect(shortDate(ago(5 * 3600_000), NOW)).toBe('5h');
    expect(shortDate(ago(5 * 86400_000), NOW)).toBe('5d');
  });
  it('is the day within six months, the year before', () => {
    expect(shortDate(new Date(2026, 9, 14, 14, 59).getTime(), NOW)).toBe('Oct 14');
    expect(shortDate(new Date(2024, 2, 1).getTime(), NOW)).toBe('2024');
    expect(shortDate(null, NOW)).toBe('');
  });
  it('is never longer than six characters', () => {
    for (let d = 0; d < 900; d += 7) expect(shortDate(ago(d * 86400_000), NOW).length).toBeLessThanOrEqual(6);
  });

  it('leaves room for the wider gutter while the window is used by touch', () => {
    // 50 px of buttons against the 4 ch already counted.
    expect(touchGutterExtraCh(7)).toBe(4);
    expect(touchGutterExtraCh(10)).toBe(1);
    expect(touchGutterExtraCh(20)).toBe(0);
  });
});
