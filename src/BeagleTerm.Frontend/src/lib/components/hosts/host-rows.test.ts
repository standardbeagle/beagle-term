import { describe, it, expect } from 'vitest';
import { CONTAINER_FLAG_CPU_SHARE, containerGroup, machineViews, measureText } from './host-rows';
import type { HostResourcesReply } from '$lib/types/host-resources';

const NOW = Date.parse('2026-12-05T22:00:00Z');

describe('host rows', () => {
  it('flags a container group when its uncapped containers take 10% of the cores or 25% of the memory', () => {
    expect(CONTAINER_FLAG_CPU_SHARE).toBe(0.1);
    const items = (cpu: number, mem: number, uncapped = true) =>
      ({ runtime: 'docker', measuredAtMs: NOW, items: [{ id: 'a', name: 'a', cpuCores: cpu, memMb: mem, uncapped, cpuLimitCores: uncapped ? null : 4 }] });
    expect(containerGroup(items(0.9, 100), 10, 16000)!.flagged).toBe(false);
    expect(containerGroup(items(1.0, 100), 10, 16000)!.flagged).toBe(true);
    expect(containerGroup(items(0.1, 4000), 10, 16000)!.flagged).toBe(true);
    // A capped container never flags the group, however busy: its limit bounds it.
    expect(containerGroup(items(4, 8000, false), 10, 16000)!.flagged).toBe(false);
    expect(containerGroup({ runtime: 'docker', measuredAtMs: NOW, items: [] }, 10, 16000)).toBeUndefined();
  });

  it("shows this computer's own use (its distros taken off), its distro beside it, and an unreachable host with why", () => {
    const reply: HostResourcesReply = { machines: [
      { name: 'tablet', capCores: 8, capMemMb: 16000, rows: [
        { key: 'local', label: 'this computer', kind: 'local', thisComputer: true, ownCpuCores: 3, ownMemUsedMb: 8000,
          reading: { hostname: 'tablet', os: 'windows', logicalCores: 8, memTotalMb: 16000, cpuCores: 5, memUsedMb: 11000, measuredAtMs: NOW, processes: [] } },
        { key: 'Ubuntu', label: 'Ubuntu', kind: 'wsl', thisComputer: true,
          reading: { hostname: 'tablet', os: 'linux', wsl: 'Ubuntu', logicalCores: 8, memTotalMb: 7900, cpuCores: 2, memUsedMb: 3000, measuredAtMs: NOW, processes: [] } }
      ] },
      { name: 'down', rows: [{ key: 'u@down:22', label: 'down', kind: 'workspace', thisComputer: false, error: 'The host did not answer in time' }] }
    ] };
    const [here, down] = machineViews(reply);
    expect(here.rows.map((r) => [r.name, r.tag])).toEqual([['tablet', 'windows'], ['Ubuntu', 'linux · wsl']]);
    expect(measureText(here.rows[0].measured, NOW)).toBe('3 cores · 7.8 GB');
    expect(here.rows[0].measured.source).toContain('less its WSL distros');
    expect(down.rows[0].state).toBe('unreachable');
    expect(down.rows[0].measured.state).toBe('unknown');
    expect(measureText(down.rows[0].measured, NOW)).toBe('unknown');
  });
});
