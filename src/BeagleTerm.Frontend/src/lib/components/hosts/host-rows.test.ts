import { describe, it, expect } from 'vitest';
import {
  CONTAINER_FLAG_CPU_SHARE, bubbleAlerts, containerGroup, diskFreeView, groupAttention, indicators, machineViews, measureText, shareAlerts, sumTotal, treeOpen
} from './host-rows';
import type { HostResourcesReply } from '$lib/types/host-resources';

const NOW = Date.parse('2026-12-05T22:00:00Z');

describe('host rows', () => {
  it("shows the free disk of the volume that most needs a look, with the daemon's level, and nothing when unknown", () => {
    expect(diskFreeView(undefined)).toBeUndefined();
    expect(diskFreeView([])).toBeUndefined();
    expect(diskFreeView([{ mount: '/home', totalMb: 1_048_576, freeMb: 614_400, level: 'ok' }]))
      .toEqual({ text: '/home 600.0 GB free', level: 'ok', title: '/home: 600.0 GB free of 1,024.0 GB (58.6%)' });
    const d = diskFreeView([
      { mount: '/', totalMb: 100_000, freeMb: 50_000, level: 'ok' },
      { mount: '/work', totalMb: 512_000, freeMb: 15_360, level: 'warning' },
      { mount: '/scratch', totalMb: 512_000, freeMb: 2_048, level: 'error' }
    ])!;
    expect(d.text).toBe('/scratch 2.0 GB free');
    expect(d.level).toBe('error');
    expect(d.title).toContain('nearly full');
  });

  it('flags a container group when its uncapped containers take 10% of the cores or 25% of the memory', () => {
    expect(CONTAINER_FLAG_CPU_SHARE).toBe(0.1);
    const items = (cpu: number, mem: number, uncapped = true) =>
      ({ runtime: 'docker', measuredAtMs: NOW, items: [{ id: 'a', name: 'a', cpuCores: cpu, memMb: mem, uncapped, cpuLimitCores: uncapped ? null : 4 }] });
    expect(containerGroup(items(0.9, 100), 10, 16000)!.flagged).toBe(false);
    expect(containerGroup(items(1.0, 100), 10, 16000)!.flagged).toBe(true);
    expect(containerGroup(items(0.1, 4000), 10, 16000)!.flagged).toBe(true);
    expect(containerGroup(items(4, 8000, false), 10, 16000)!.flagged).toBe(false);
    expect(containerGroup({ runtime: 'docker', measuredAtMs: NOW, items: [] }, 10, 16000)).toBeUndefined();
  });

  it("this computer's total is its system-wide reading; its own row is its use less the distros; a host's alerts are kept", () => {
    const reply: HostResourcesReply = { machines: [
      { name: 'tablet', capCores: 8, capMemMb: 16000, rows: [
        { key: 'local', label: 'this computer', kind: 'local', thisComputer: true, ownCpuCores: 3, ownMemUsedMb: 8000,
          reading: { hostname: 'tablet', os: 'windows', logicalCores: 8, memTotalMb: 16000, cpuCores: 5, memUsedMb: 11000, measuredAtMs: NOW, processes: [],
            alerts: [{ kind: 'disk', level: 'error', reason: 'C:\\ 1.2 GB free (0.5%)' }] } },
        { key: 'Ubuntu', label: 'Ubuntu', kind: 'wsl', thisComputer: true,
          reading: { hostname: 'tablet', os: 'linux', wsl: 'Ubuntu', logicalCores: 8, memTotalMb: 7900, cpuCores: 2, memUsedMb: 3000, measuredAtMs: NOW, processes: [],
            containers: { runtime: 'docker', measuredAtMs: NOW, items: [{ id: 'c', name: 'db', cpuCores: 0.1, memMb: 200, uncapped: true }] } } }
      ] },
      { name: 'down', rows: [{ key: 'u@down:22', label: 'down', kind: 'workspace', thisComputer: false, error: 'The host did not answer in time' }] }
    ] };
    const [here, down] = machineViews(reply);
    expect(here.total).toMatchObject({ state: 'measured', cores: 5, memMb: 11000 });
    expect(here.rows.map((r) => [r.name, r.tag])).toEqual([['tablet', 'windows'], ['Ubuntu', 'linux · wsl']]);
    expect(measureText(here.rows[0].measured, NOW)).toBe('3 cores · 7.8 GB');
    expect(here.alerts).toEqual([{ kind: 'disk', level: 'error', reason: 'tablet: C:\\ 1.2 GB free (0.5%)' }]);
    // The distro's container is details on its row; the machine's rows are only its two hosts.
    expect(here.rows[1].containers?.items.map((i) => i.name)).toEqual(['db']);
    expect(down.rows[0].state).toBe('unreachable');
    expect(down.total.state).toBe('unknown');
  });

  it('sums a machine: measured when every target is known, partial (a floor, naming the rest) when not, unknown when none is', () => {
    const r = (name: string, cores?: number) => ({ name, measured: cores === undefined ? { state: 'unknown' as const } : { state: 'measured' as const, cores, memMb: 1000 } });
    expect(sumTotal([r('a', 2), r('b', 3)])).toMatchObject({ state: 'measured', cores: 5, memMb: 2000 });
    expect(sumTotal([r('a', 2), r('b')])).toMatchObject({ state: 'partial', cores: 2, missing: ['b'] });
    expect(measureText(sumTotal([r('a', 2), r('b')]), NOW)).toBe('≥ 2 cores · 1000 MB (partial: b unknown)');
    expect(sumTotal([r('a'), r('b')])).toMatchObject({ state: 'unknown', missing: ['a', 'b'] });
  });

  it("bubbles every target's alerts to the machine — worst level per kind, each reason named — and draws them as icons", () => {
    const bubbled = bubbleAlerts([
      { name: 'box', alerts: [{ kind: 'io', level: 'warning', reason: 'sda 97% busy' }, { kind: 'disk', level: 'warning', reason: '/ 15 GB free (3%)' }] },
      { name: 'box-win', alerts: [...shareAlerts(['cores']), { kind: 'disk', level: 'error', reason: 'C:\\ 0 MB free (0%)' }] }
    ]);
    expect(bubbled.map((a) => [a.kind, a.level])).toEqual([['cpu', 'warning'], ['io', 'warning'], ['disk', 'error']]);
    expect(bubbled[2].reason).toBe('box: / 15 GB free (3%); box-win: C:\\ 0 MB free (0%)');
    const icons = indicators([...bubbled, { kind: 'memory', level: 'error', reason: 'memory 99% used' }]);
    expect(icons.map((i) => [i.kind, i.level, i.glyph])).toEqual([['load', 'error', '▲'], ['io', 'warning', '⇅'], ['disk', 'error', '◧']]);
    expect(indicators([])).toEqual([]);
  });

  it('the dock starts closed and the panel open; a remembered choice wins; attention is imbalance, unknown, partial or any alert', () => {
    expect([treeOpen('dock', undefined), treeOpen('panel', undefined), treeOpen('dock', true), treeOpen('panel', false)]).toEqual([false, true, true, false]);
    const calm = { id: 'm', name: 'm', imbalanced: false, rows: [], alerts: [], total: { state: 'measured' as const, cores: 1 } };
    expect(groupAttention(calm)).toBe(false);
    expect(groupAttention({ ...calm, total: { state: 'partial' } })).toBe(true);
    expect(groupAttention({ ...calm, alerts: [{ kind: 'io', level: 'warning', reason: 'x' }] })).toBe(true);
  });
});
