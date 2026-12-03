import { describe, it, expect } from 'vitest';
import { dockHostLines, dockHostLineLabel, percentText, sparklineGeometry, usageIncomplete } from './fleet-dock-lines';
import { fixtureSnapshot } from '$lib/components/fleet/fleet-fixtures';
import type { FleetUsage } from '$lib/types/fleet';

const gaps = (n: number) => Array<number | null>(n).fill(null);

const usage: FleetUsage = {
  start: 0,
  step: 60_000,
  hosts: [
    { name: 'basebox', cpu: [...gaps(27), 90, 120, 95], mem: [...gaps(28), 60, 61], cpuNow: 95, memNow: 61, nowAt: 1 },
    { name: 'hub', cpu: [...gaps(29), 40], mem: [...gaps(29), 50], cpuNow: 40, memNow: 50, nowAt: 1 }
  ],
  machines: [
    { name: 'mac', cpu: gaps(30), mem: gaps(30), bookedOnly: true },
    { name: 'basebox', cpu: [...gaps(29), 10], mem: [...gaps(29), 10], cpuNow: 10, memNow: 10 }
  ]
};

describe('dockHostLines', () => {
  it('draws one line per physical host — a Windows box and its WSL distro are one — in the panel order', () => {
    const lines = dockHostLines(fixtureSnapshot({ usage }));
    expect(lines.map((l) => [l.name, l.surfaces])).toEqual([
      ['hub', ['hub']],
      ['basebox', ['basebox', 'basebox-win']],
      ['buildhost3', ['buildhost3']],
      ['basebox2-win', ['basebox2-win']],
      ['mac', ['mac']]
    ]);
  });

  it("takes the host's own series over a surface's of the same name, and a lone machine's under its name", () => {
    const lines = dockHostLines(fixtureSnapshot({ usage }));
    expect(lines.find((l) => l.name === 'basebox')!.usage!.cpuNow).toBe(95);
    expect(lines.find((l) => l.name === 'mac')!.usage!.bookedOnly).toBe(true);
    expect(lines.find((l) => l.name === 'buildhost3')!.usage).toBeNull();
    // An older daemon sends no usage: every line still draws, with no sparklines.
    expect(dockHostLines(fixtureSnapshot()).every((l) => l.usage === null)).toBe(true);
  });

  it("states the host's worst surface and says why on each one that is not fine", () => {
    const lines = dockHostLines(fixtureSnapshot());
    const by = (n: string) => lines.find((l) => l.name === n)!;
    expect(by('hub').state).toBe('ok');
    expect(by('hub').problems).toEqual([]);
    expect(by('buildhost3').state).toBe('unreachable');
    expect(by('buildhost3').problems).toEqual(['buildhost3: ssh: connect to host buildhost3 port 22: timed out']);
    expect(by('basebox2-win').state).toBe('no-tman');
    expect(by('mac').state).toBe('stale');

    const split = fixtureSnapshot({
      machines: fixtureSnapshot().machines.map((m) => m.name === 'basebox-win' ? { ...m, state: 'unreachable', error: 'did not answer in time' } : m)
    });
    const ab = dockHostLines(split).find((l) => l.name === 'basebox')!;
    expect(ab.state).toBe('unreachable');
    expect(ab.problems).toEqual(['basebox-win: did not answer in time']);
  });

  it('counts agent slots and runs over every surface of the host', () => {
    const lines = dockHostLines(fixtureSnapshot());
    const hub = lines.find((l) => l.name === 'hub')!;
    expect(hub.agents).toEqual({ used: 3, budget: 4 });
    // r1 running + a1 admitted; r2 waiting; r4 exited counts as neither.
    expect([hub.running, hub.waiting]).toEqual([2, 1]);
    const ab = lines.find((l) => l.name === 'basebox')!;
    expect(ab.agents).toBeNull();
    expect([ab.running, ab.waiting]).toEqual([2, 0]); // r3 on the WSL side, the lease l1 on the Windows side
  });

  it('says, never hides, that a surface tman cannot measure counts its bookings only', () => {
    // basebox: the WSL side measured, the Windows side bookings only — its CI runners and browsers
    // are not in the figure, so the line must not read as idler than the machine is.
    const partial: FleetUsage = {
      ...usage,
      hosts: [{ ...usage.hosts[0], partial: true }, usage.hosts[1]],
      machines: [...usage.machines, { name: 'basebox-win', cpu: gaps(30), mem: gaps(30), cpuNow: 25, bookedOnly: true }]
    };
    const lines = dockHostLines(fixtureSnapshot({ usage: partial }));
    const ab = lines.find((l) => l.name === 'basebox')!;
    expect(ab.unmeasured).toEqual(['basebox-win']);
    expect(usageIncomplete(ab)).toBe(true);
    expect(dockHostLineLabel(ab)).toContain('* basebox-win: bookings only, tman cannot measure its load, so unbooked work there is not counted');
    expect(usageIncomplete(lines.find((l) => l.name === 'hub')!)).toBe(false);
    expect(usageIncomplete(lines.find((l) => l.name === 'mac')!)).toBe(true);
  });

  it('is empty without a snapshot', () => {
    expect(dockHostLines(null)).toEqual([]);
  });

  it('says the whole line in words, for its accessible name and tooltip', () => {
    const lines = dockHostLines(fixtureSnapshot({ usage }));
    expect(dockHostLineLabel(lines[0])).toBe('hub, ok, CPU 40%, memory 50%, agents 3 of 4, 2 running, 1 waiting');
    expect(dockHostLineLabel(lines.find((l) => l.name === 'buildhost3')!))
      .toBe('buildhost3, unreachable, 0 running, 0 waiting. buildhost3: ssh: connect to host buildhost3 port 22: timed out');
    expect(dockHostLineLabel(lines.find((l) => l.name === 'mac')!)).toContain('CPU – booked');
  });
});

describe('percentText', () => {
  it('rounds, and marks an unknown value', () => {
    expect(percentText(41.6)).toBe('42%');
    expect(percentText(undefined)).toBe('–');
    expect(percentText(null)).toBe('–');
  });
});

describe('sparklineGeometry', () => {
  it('places each value at its bucket on a 0..100 scale inside the padding', () => {
    const g = sparklineGeometry([0, 50, 100], 23, 13, 1.5);
    expect(g.path).toBe('M1.5 11.5L11.5 6.5L21.5 1.5');
    expect(g.dots).toEqual([]);
    expect(g.last).toEqual([21.5, 1.5]);
    expect(g.max).toBe(100);
  });

  it('breaks the line at a gap, draws a lone value as a dot, and ends on the newest value', () => {
    const g = sparklineGeometry([10, 20, null, 30, null, 40, 50, null], 73, 13, 1.5);
    const runs = g.path.split('M').filter(Boolean);
    expect(runs).toHaveLength(2);           // [10,20] and [40,50]: the gap is not bridged
    expect(g.dots).toHaveLength(1);         // 30 stands alone
    expect(g.dots[0][0]).toBe(31.5);        // at its own bucket: gaps keep their width
    expect(g.last![0]).toBe(61.5);          // the newest value, though the last bucket is empty
  });

  it('widens the scale past 100 for a value over capacity', () => {
    const g = sparklineGeometry([150, 50], 13, 13, 1.5);
    expect(g.max).toBe(150);
    expect(g.path).toBe('M1.5 1.5L11.5 8.2');
  });

  it('draws nothing for no values, and tolerates junk', () => {
    expect(sparklineGeometry([], 10, 10)).toEqual({ path: '', dots: [], last: null, max: 100 });
    const g = sparklineGeometry([null, Number.NaN, null], 10, 10);
    expect([g.path, g.dots, g.last]).toEqual(['', [], null]);
  });
});
