import { describe, it, expect } from 'vitest';
import { hostViews } from './fleet-host-view';
import { machineViews } from '../hosts/host-rows';
import type { FleetSnapshot } from '$lib/types/fleet';
import type { HostResourcesReply } from '$lib/types/host-resources';

const NOW = Date.parse('2026-12-05T22:00:00Z');

function snapshot(): FleetSnapshot {
  return {
    rev: 1, at: NOW, instanceId: 'i', allocations: [], agents: [],
    machines: [
      { name: 'box', role: 'runner', reach: 'ssh', state: 'ok', host: 'box', os: 'linux', surface: 'wsl', capacity: { cores: 12, memMb: 48000 }, queues: [] },
      { name: 'box-win', role: 'e2e', reach: 'local', state: 'ok', host: 'box', os: 'windows', surface: 'native', capacity: { cores: 12, memMb: 65000 }, queues: [] },
      { name: 'ghost', role: 'dev', reach: 'none', state: 'unreachable', error: 'the inventory gives no ssh or wsl target for it', host: 'ghost', queues: [] }
    ],
    hosts: [
      { name: 'box', cores: 12, memMb: 65000, surfaces: ['box', 'box-win'], split: {
        cores: 12, memMb: 65536, capSource: 'tman', imbalanced: true, userReserve: { cores: 2, memMb: 8192 },
        sides: [
          { machine: 'box', os: 'linux', surface: 'wsl', state: 'ok', share: 0.5, shareCap: { cores: 5, memMb: 28672 },
            booked: { cores: 4, memMb: 6144 }, measured: { state: 'measured', cores: 5, memMb: 12144, at: NOW } },
          { machine: 'box-win', os: 'windows', surface: 'native', state: 'ok', share: 0.5, shareCap: { cores: 5, memMb: 28672 },
            booked: { cores: 1, memMb: 2048 }, measured: { state: 'unknown', at: NOW - 27 * 3_600_000, reason: 'too old' }, over: undefined }
        ] } },
      { name: 'ghost', surfaces: ['ghost'] }
    ]
  } as unknown as FleetSnapshot;
}

const core: HostResourcesReply = { machines: [
  { name: 'box', capCores: 12, capMemMb: 65000, rows: [
    { key: 'local', label: 'this computer', kind: 'local', thisComputer: true, ownCpuCores: 6, ownMemUsedMb: 20000,
      reading: { hostname: 'box', os: 'windows', logicalCores: 12, memTotalMb: 65000, cpuCores: 11, memUsedMb: 32000, measuredAtMs: NOW, processes: [],
        alerts: [{ kind: 'io', level: 'warning', reason: '0 C: queue 3.1' }] } },
    { key: 'Ubuntu', label: 'Ubuntu', kind: 'wsl', thisComputer: true,
      reading: { hostname: 'box', os: 'linux', wsl: 'Ubuntu', logicalCores: 12, memTotalMb: 48000, cpuCores: 5, memUsedMb: 12000, measuredAtMs: NOW, processes: [],
        containers: { runtime: 'docker', measuredAtMs: NOW, items: [{ id: 'a', name: 'wp-db', cpuCores: 2, memMb: 1800, uncapped: true }] } } }
  ] },
  { name: 'laptop', rows: [{ key: 'u@laptop:22', label: 'laptop', kind: 'workspace', thisComputer: false,
    reading: { hostname: 'laptop', os: 'linux', logicalCores: 4, memTotalMb: 8000, cpuCores: 1, memUsedMb: 2000, measuredAtMs: NOW, processes: [] } }] }
] };

describe('fleet host views', () => {
  it("draws every inventory surface — an unreachable one with why — and a pair's shares, bookings and imbalance", () => {
    const views = hostViews(snapshot(), []);
    expect(views.map((v) => v.name)).toEqual(['box', 'ghost']);
    const box = views[0];
    expect(box.imbalanced).toBe(true);
    expect(box.rows.map((r) => r.id)).toEqual(['box', 'box-win']);
    expect(box.rows[0].share).toEqual({ fraction: 0.5, cores: 5, memMb: 28672 });
    expect(box.rows[1].measured.state).toBe('unknown');
    expect(views[1].rows[0].state).toBe('unreachable');
    expect(views[1].rows[0].error).toContain('no ssh or wsl target');
    // No total from the daemon and box-win unknown: the known side summed, marked partial.
    expect(box.total).toMatchObject({ state: 'partial', cores: 5, memMb: 12144, missing: ['box-win'] });
  });

  it("takes the daemon's machine total when it sends one, and a side over its share is an overload alert on the machine", () => {
    const snap = snapshot();
    const split = snap.hosts![0].split!;
    split.total = { state: 'measured', cores: 13, memMb: 34192, at: NOW, source: 'the sum of box, box-win' };
    split.sides[1].over = ['cores'];
    const box = hostViews(snap, [])[0];
    expect(box.total).toMatchObject({ state: 'measured', cores: 13, memMb: 34192 });
    expect(box.rows[1].alerts).toEqual([{ kind: 'cpu', level: 'warning', reason: 'over its share (cores)' }]);
    expect(box.alerts).toEqual([{ kind: 'cpu', level: 'warning', reason: 'box-win: over its share (cores)' }]);
  });

  it("layers BeagleTerm's measurement in: containers on the distro's row, this computer's use where tman has none, unknown hosts alone", () => {
    const views = hostViews(snapshot(), machineViews(core));
    expect(views.map((v) => v.name)).toEqual(['laptop', 'box', 'ghost']);
    const box = views[1];
    // No row added: this computer is the surface reached locally, the distro is the WSL surface.
    expect(box.rows.map((r) => r.id)).toEqual(['box', 'box-win']);
    expect(box.rows[0].containers?.items.map((i) => i.name)).toEqual(['wp-db']);
    // tman's reading is used where it has one…
    expect(box.rows[0].measured.cores).toBe(5);
    // …and BeagleTerm's where it is unknown: Windows' own use, its WSL VM taken off.
    expect(box.rows[1].measured).toMatchObject({ state: 'measured', cores: 6, memMb: 20000, source: 'measured by BeagleTerm' });
    // The machine's total: this computer's system-wide counters (the WSL VM inside), not the partial fleet sum.
    expect(box.total).toMatchObject({ state: 'measured', cores: 11, memMb: 32000 });
    // Its daemon's alerts land on its row and bubble up to the machine.
    expect(box.rows[1].alerts.map((a) => a.kind)).toEqual(['io']);
    expect(box.alerts).toEqual([{ kind: 'io', level: 'warning', reason: 'box-win: 0 C: queue 3.1' }]);
  });

  it("carries the daemon's disk reading and alert onto the machine's row, unknown stays absent, and BeagleTerm's own volumes win", () => {
    const snap = snapshot();
    snap.machines[0].volumes = [{ mount: '/', totalMb: 479118, freeMb: 675, level: 'error' }];
    snap.machines[0].alerts = [{ kind: 'disk', level: 'error', reason: '/ 675 MB free (0.1%)' }];
    const box = hostViews(snap, [])[0];
    expect(box.rows[0].volumes).toEqual([{ mount: '/', totalMb: 479118, freeMb: 675, level: 'error' }]);
    expect(box.rows[0].alerts).toEqual([{ kind: 'disk', level: 'error', reason: '/ 675 MB free (0.1%)' }]);
    expect(box.alerts).toEqual([{ kind: 'disk', level: 'error', reason: 'box: / 675 MB free (0.1%)' }]);
    // box-win's disk was not read: no volume, no alert.
    expect(box.rows[1].volumes).toBeUndefined();
    expect(box.rows[1].alerts).toEqual([]);

    // BeagleTerm measures the WSL row's volumes itself: its reading replaces the fleet's, and so does its verdict.
    const measured: HostResourcesReply = { machines: [{ name: 'box', rows: [{ key: 'Ubuntu', label: 'Ubuntu', kind: 'wsl', thisComputer: true,
      reading: { hostname: 'box', os: 'linux', wsl: 'Ubuntu', logicalCores: 12, memTotalMb: 48000, cpuCores: 5, memUsedMb: 12000, measuredAtMs: NOW, processes: [],
        volumes: [{ mount: '/', totalMb: 479118, freeMb: 900, level: 'error' }],
        alerts: [{ kind: 'disk', level: 'error', reason: '/ 900 MB free (0.2%)' }] } }] }] };
    const merged = hostViews(snap, machineViews(measured)).find((v) => v.name === 'box')!;
    expect(merged.rows[0].volumes?.[0].freeMb).toBe(900);
    expect(merged.rows[0].alerts.filter((a) => a.kind === 'disk')).toEqual([{ kind: 'disk', level: 'error', reason: '/ 900 MB free (0.2%)' }]);
  });

  it('without any inventory, this computer and its distro are still a pair', () => {
    const only = {
      rev: 1, at: NOW, instanceId: 'i', allocations: [], agents: [], hosts: [],
      machines: [{ name: 'box', role: 'local', reach: 'local', state: 'no-tman', error: 'tman is not installed there', queues: [] }]
    } as unknown as FleetSnapshot;
    const views = hostViews(only, machineViews(core));
    const box = views.find((v) => v.name === 'box')!;
    expect(box.rows.map((r) => r.name)).toEqual(['box', 'Ubuntu']);
    expect(box.rows[0].measured.state).toBe('measured');
  });
});
