import { describe, expect, it } from 'vitest';
import { countText, distinctNames, headerRoom, layoutStrip, runningFor, type StripItem } from './live-strip';

const item = (key: string, state: StripItem['state'], machineNumber = 1, startedAt = 0): StripItem => ({
  key, name: key, state, machineNumber, machineLabel: `m${machineNumber}`, startedAt
});

describe('headerRoom', () => {
  it('gives fewer needs-you buttons and the short texts as the row narrows', () => {
    expect([1200, 900, 899, 760, 759, 640, 639, 340, 339, 212].map(headerRoom)).toEqual([
      { needsYou: 3, short: false, tiny: false }, { needsYou: 3, short: false, tiny: false },
      { needsYou: 2, short: false, tiny: false }, { needsYou: 2, short: false, tiny: false },
      { needsYou: 2, short: true, tiny: false }, { needsYou: 2, short: true, tiny: false },
      { needsYou: 1, short: true, tiny: false }, { needsYou: 1, short: true, tiny: false },
      { needsYou: 1, short: true, tiny: true }, { needsYou: 1, short: true, tiny: true }
    ]);
  });
});

describe('layoutStrip', () => {
  it('puts needs-you first across machines, then groups by machine number, working before quiet before idle', () => {
    const layout = layoutStrip([
      item('idle2', 'ready', 2), item('work1', 'working', 1), item('ask', 'needs-input', 2), item('quiet1', 'stalled', 1)
    ], 10);
    expect(layout.needsYou.map((i) => i.key)).toEqual(['ask']);
    expect(layout.groups.map((g) => [g.machineNumber, g.items.map((i) => i.key)])).toEqual([[1, ['work1', 'quiet1']], [2, ['idle2']]]);
    expect(layout.multiMachine).toBe(true);
  });

  it('never overflows a needs-you chip into +N; a cluster too wide shows one and +N need you', () => {
    const layout = layoutStrip([item('a', 'needs-input'), item('b', 'needs-input'), item('c', 'needs-input'), item('w', 'working')], 2);
    expect(layout.needsYou.map((i) => i.key)).toEqual(['a']);
    expect(layout.needsYouMore).toBe(2);
    expect(layout.overflow).toBe(1);
    const wider = layoutStrip(['a', 'b', 'c', 'd'].map((k) => item(k, 'needs-input')), 3);
    expect([wider.needsYou.map((i) => i.key), wider.needsYouMore]).toEqual([['a', 'b'], 2]);
  });

  it('counts disconnected apart and never folds them into +N', () => {
    const layout = layoutStrip([item('w', 'working'), item('x', 'disconnected'), item('y', 'working')], 1);
    expect(layout.disconnected).toBe(1);
    expect(layout.overflow).toBe(1);
    expect(countText(layout)).toBe('2 live');
  });

  it('says how many need you in the count', () => {
    expect(countText(layoutStrip([item('a', 'needs-input'), item('b', 'working')], 5))).toBe('2 live · 1 needs you');
  });
});

describe('names and times', () => {
  it('adds an ordinal to a repeated name', () => {
    const names = distinctNames([{ key: '1', name: 'claude' }, { key: '2', name: 'claude' }, { key: '3', name: 'htop' }]);
    expect([...names.values()]).toEqual(['claude', 'claude #2', 'htop']);
  });
  it('shows running time only past a minute', () => {
    expect(runningFor(0, 30_000)).toBe('');
    expect(runningFor(0, 6 * 60_000)).toBe('6m');
    expect(runningFor(0, 64 * 60_000)).toBe('1h 4m');
  });
});
