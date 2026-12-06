// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({ hosts: null as unknown }));

vi.mock('$lib/stores/messages', () => ({
  send: () => {},
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (type: string, payload: { key?: string }) => type === 'host:resources'
    ? (h.hosts ? { ok: true, value: h.hosts } : { ok: false, error: { message: 'no' } })
    : { ok: true, value: { key: payload.key, value: null } }
}));

import { mount, unmount, flushSync } from 'svelte';
import FleetDockLines from './FleetDockLines.svelte';
import { hostTreeStore } from '$lib/stores/host-tree.svelte';
import { hostResourcesStore } from '$lib/stores/host-resources.svelte';
import type { FleetSnapshot } from '$lib/types/fleet';
import type { HostResourcesReply } from '$lib/types/host-resources';

const NOW = Date.now();

function snapshot(): FleetSnapshot {
  return {
    rev: 1, at: NOW, instanceId: 'i', allocations: [], agents: [],
    machines: [
      { name: 'box', role: 'runner', reach: 'ssh', state: 'ok', host: 'box', os: 'linux', surface: 'wsl', capacity: { cores: 12, memMb: 48000 }, queues: [] },
      { name: 'box-win', role: 'e2e', reach: 'local', state: 'ok', host: 'box', os: 'windows', surface: 'native', capacity: { cores: 12, memMb: 65000 }, queues: [] },
      { name: 'lone', role: 'runner', reach: 'ssh', state: 'ok', host: 'lone', os: 'linux', surface: 'native', capacity: { cores: 8, memMb: 16000 }, queues: [] }
    ],
    hosts: [
      { name: 'box', cores: 12, memMb: 65536, surfaces: ['box', 'box-win'], split: {
        cores: 12, memMb: 65536, capSource: 'tman', imbalanced: false,
        total: { state: 'partial', cores: 6, memMb: 16384, at: NOW, source: 'the sum of box; box-win unknown', missing: ['box-win'] },
        sides: [
          { machine: 'box', os: 'linux', surface: 'wsl', state: 'ok', share: 0.5, shareCap: { cores: 6, memMb: 32768 },
            booked: { cores: 4, memMb: 6144 }, measured: { state: 'measured', cores: 6, memMb: 16384, at: NOW } },
          { machine: 'box-win', os: 'windows', surface: 'native', state: 'ok', share: 0.5, shareCap: { cores: 6, memMb: 32768 },
            booked: { cores: 1, memMb: 2048 }, measured: { state: 'unknown', at: NOW - 3_600_000, reason: 'too old' } }
        ] } },
      { name: 'lone', surfaces: ['lone'] }
    ]
  } as unknown as FleetSnapshot;
}

/** BeagleTerm's own readings: this computer (box-win) system-wide, its distro with SUPPORTING containers and a full disk. */
const core: HostResourcesReply = { machines: [
  { name: 'box', capCores: 12, capMemMb: 65536, rows: [
    { key: 'local', label: 'this computer', kind: 'local', thisComputer: true, ownCpuCores: 3, ownMemUsedMb: 9000,
      reading: { hostname: 'box', os: 'windows', logicalCores: 12, memTotalMb: 65536, cpuCores: 9, memUsedMb: 26000, measuredAtMs: NOW, processes: [] } },
    { key: 'Ubuntu', label: 'box', kind: 'wsl', thisComputer: true,
      reading: { hostname: 'box', os: 'linux', wsl: 'box', logicalCores: 12, memTotalMb: 48000, cpuCores: 6, memUsedMb: 16384, measuredAtMs: NOW, processes: [],
        alerts: [{ kind: 'disk', level: 'error', reason: '/ 0 MB free (0%)' }],
        containers: { runtime: 'docker', measuredAtMs: NOW, items: [{ id: 'c1', name: 'wp-db', cpuCores: 2, memMb: 1800, uncapped: true }] } } }
  ] }
] };

let target: HTMLElement;
let app: ReturnType<typeof mount> | null = null;

async function render() {
  target = document.createElement('div');
  document.body.appendChild(target);
  app = mount(FleetDockLines, { target, props: { snapshot: snapshot(), onOpen: () => {} } });
  await hostResourcesStore.refresh();
  await new Promise((r) => setTimeout(r, 0));
  flushSync();
}

const machines = () => [...target.querySelectorAll<HTMLElement>('[data-testid="dock-fleet-machine"]')];
const children = () => [...target.querySelectorAll<HTMLElement>('[data-testid="dock-fleet-child"]')];

beforeEach(() => {
  hostTreeStore.resetForTests();
  hostResourcesStore.resetForTests();
  h.hosts = null;
});

afterEach(() => {
  if (app) unmount(app);
  app = null;
  target?.remove();
});

describe('FleetDockLines (the mini view)', () => {
  it('collapsed, every machine is ONE line — no children, no containers', async () => {
    h.hosts = core;
    await render();
    expect(machines().map((m) => m.dataset.host)).toEqual(['box', 'lone']);
    expect(target.querySelectorAll('[data-testid="dock-fleet-host"]')).toHaveLength(2);
    expect(children()).toHaveLength(0);
    expect(target.textContent).not.toContain('wp-db');
    // The machine's total: this computer's system-wide counters, 9 of 12 cores, 26000 of 65536 MB.
    const box = target.querySelector<HTMLElement>('[data-testid="dock-fleet-host"][data-host="box"]')!;
    expect(box.dataset.total).toBe('measured');
    expect(box.querySelector('[data-testid="dock-fleet-cpu"]')!.textContent).toBe('75%');
    expect(box.querySelector('[data-testid="dock-fleet-mem"]')!.textContent).toBe('40%');
    // A child's full disk and its unknown sibling bubble up to the closed line: an icon and a flag, in the line.
    const icon = box.querySelector<HTMLElement>('[data-testid="dock-fleet-indicator"]')!;
    expect([icon.dataset.kind, icon.dataset.level]).toEqual(['disk', 'error']);
    expect(icon.title).toContain('/ 0 MB free');
    expect(box.querySelector('[data-testid="dock-fleet-flag"]')).not.toBeNull();
    expect(box.dataset.flagged).toBe('true');
  });

  it('expanded, a machine shows its work targets, one line each, and still no supporting containers', async () => {
    h.hosts = core;
    await render();
    target.querySelector<HTMLButtonElement>('[data-testid="dock-fleet-tree"]')!.click();
    flushSync();
    expect(children().map((c) => c.dataset.child)).toEqual(['box', 'box-win']);
    expect(target.textContent).not.toContain('wp-db');
    // Each child: its use against its share. box-win's comes from BeagleTerm (its own use, the VM taken off).
    const [wsl, win] = children();
    expect(wsl.querySelector('[data-testid="dock-fleet-cpu"]')!.textContent).toBe('6/6');
    expect(win.querySelector('[data-testid="dock-fleet-cpu"]')!.textContent).toBe('3/6');
    expect(wsl.querySelector('[data-testid="dock-fleet-indicator"]')!.getAttribute('data-kind')).toBe('disk');
    // The single-target machine has no tree.
    expect(target.querySelector('[data-testid="dock-fleet-machine"][data-host="lone"] [data-testid="dock-fleet-tree"]')).toBeNull();
  });

  it('remembers the open machine as a preference of the dock', async () => {
    await render();
    expect(hostTreeStore.choice('dock', 'box')).toBeUndefined();
    target.querySelector<HTMLButtonElement>('[data-testid="dock-fleet-tree"]')!.click();
    flushSync();
    expect(hostTreeStore.choice('dock', 'box')).toBe(true);
    expect(hostTreeStore.choice('panel', 'box')).toBeUndefined();
    unmount(app!);
    app = null;
    target.remove();
    await render();
    expect(children()).toHaveLength(2);
  });

  it('without a system-wide reading the machine shows the known part as a floor, marked, never as the whole', async () => {
    await render();
    const box = target.querySelector<HTMLElement>('[data-testid="dock-fleet-host"][data-host="box"]')!;
    expect(box.dataset.total).toBe('partial');
    expect(box.querySelector('[data-testid="dock-fleet-cpu"]')!.textContent).toBe('≥50%');
    expect(box.querySelector('[data-testid="dock-fleet-unknown"]')).not.toBeNull();
    expect(box.getAttribute('aria-label')).toContain('box-win unknown');
  });
});
