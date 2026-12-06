// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, flushSync } from 'svelte';
import HostRows from './HostRows.svelte';
import { containerGroup, type HostGroupView } from './host-rows';

const NOW = Date.parse('2026-12-05T22:00:00Z');
const HOUR = 3_600_000;

function pair(over: boolean): HostGroupView {
  return {
    id: 'beagle-ab',
    name: 'beagle-ab',
    capCores: 12,
    capMemMb: 65536,
    imbalanced: over,
    rows: [
      {
        id: 'beagle-ab', name: 'beagle-ab', tag: 'linux · wsl', state: 'ok', capCores: 12, capMemMb: 48174,
        measured: { state: 'measured', cores: 4.2, memMb: 12144, at: NOW - 5_000 },
        booked: { cores: 4, memMb: 6144 }, share: { fraction: 0.5, cores: 5, memMb: 28672 },
        containers: containerGroup({
          runtime: 'docker', measuredAtMs: NOW, items: [
            { id: 'a1', name: 'wp-db', cpuCores: 2.5, memMb: 1800, uncapped: true },
            { id: 'b2', name: 'runfast-images', cpuCores: 0.1, memMb: 300, cpuLimitCores: 2, memLimitMb: 2048, uncapped: false }
          ]
        }, 12, 48174)
      },
      {
        id: 'beagle-ab-win', name: 'beagle-ab-win', tag: 'windows', state: 'ok',
        measured: over
          ? { state: 'measured', cores: 8, memMb: 22048, at: NOW - 30_000 }
          : { state: 'unknown', at: NOW - 27 * HOUR, reason: "beagle-ab-win's last host-load reading is too old to count" },
        booked: { cores: 1, memMb: 2048 }, share: { fraction: 0.5, cores: 5, memMb: 28672 },
        over: over ? ['cores'] : undefined
      }
    ]
  };
}

let target: HTMLElement;
let app: ReturnType<typeof mount> | null = null;

function render(group: HostGroupView, compact = false) {
  target = document.createElement('div');
  document.body.appendChild(target);
  app = mount(HostRows, { target, props: { group, now: NOW, compact } });
  flushSync();
}

afterEach(() => {
  if (app) unmount(app);
  app = null;
  target?.remove();
});

describe('HostRows', () => {
  it('draws a pair as two adjacent rows joined by a connector naming the machine and its combined cap', () => {
    render(pair(false));
    const group = target.querySelector('[data-testid="host-group"]')!;
    const rows = [...group.querySelectorAll<HTMLElement>('[data-testid="host-row"]')];
    expect(rows.map((r) => r.dataset.row)).toEqual(['beagle-ab', 'beagle-ab-win']);
    // Adjacent: one list, the Windows row the WSL row's next sibling — never merged into one row.
    expect(rows[0].parentElement).toBe(rows[1].parentElement);
    expect(rows[0].nextElementSibling).toBe(rows[1]);
    const connector = group.querySelector('[data-testid="host-connector"]')!;
    expect(connector.textContent).toContain('beagle-ab');
    expect(connector.textContent).toContain('12 cores · 64.0 GB');
    expect(group.querySelector('[data-testid="host-imbalance"]')).toBeNull();
    // Each row keeps its own figures: booked and share beside the measured use.
    expect(rows[0].querySelector('[data-testid="host-row-booked"]')!.textContent).toContain('booked 4 cores');
    expect(rows[0].querySelector('[data-testid="host-row-share"]')!.textContent).toContain('share 50% (5 cores');
  });

  it('shows a stale Windows reading as unknown with its age, never as zero', () => {
    render(pair(false));
    const win = target.querySelector<HTMLElement>('[data-row="beagle-ab-win"]')!;
    expect(win.dataset.measured).toBe('unknown');
    const text = win.querySelector('[data-testid="host-row-measured"]')!.textContent!;
    expect(text).toBe('unknown (last reading 27h old)');
    expect(text).not.toMatch(/\b0 cores\b/);
  });

  it('marks the row over its share, and the connector shows the imbalance', () => {
    render(pair(true));
    const group = target.querySelector<HTMLElement>('[data-testid="host-group"]')!;
    expect(group.dataset.imbalanced).toBe('true');
    expect(group.querySelector('[data-testid="host-imbalance"]')!.textContent).toContain('beagle-ab-win over its share');
    const win = target.querySelector<HTMLElement>('[data-row="beagle-ab-win"]')!;
    expect(win.dataset.over).toBe('true');
    expect(win.querySelector('[data-testid="host-row-over"]')!.textContent).toContain('cores');
    expect(target.querySelector<HTMLElement>('[data-row="beagle-ab"]')!.dataset.over).toBeUndefined();
  });

  it('a reading relayed through peer-load.json is fresh but secondhand, its explanation shown as detail, never as an error', () => {
    const g = pair(false);
    const why = "listing the peer's runs timed out after 2s; read peer-load.json instead";
    g.rows[1] = { ...g.rows[1], measured: { state: 'measured', cores: 8, memMb: 22048, at: NOW - 20_000, secondhand: true, detail: why }, peerNote: why };
    render(g);
    const win = target.querySelector<HTMLElement>('[data-row="beagle-ab-win"]')!;
    expect(win.dataset.measured).toBe('measured');
    expect(win.querySelector('[data-testid="host-row-measured"]')!.textContent).toBe('8 cores · 21.5 GB (secondhand)');
    expect(win.querySelector('[data-testid="host-row-secondhand"]')!.textContent).toContain(why);
    expect(win.querySelector('[data-testid="host-row-peer-note"]')!.textContent).toContain(why);
    expect(win.querySelector('.error')).toBeNull();
  });

  it('a host alone is a plain row with no connector', () => {
    render({ id: 'build3', name: 'build3', capCores: 32, imbalanced: false,
      rows: [{ id: 'build3', name: 'build3', tag: 'linux', state: 'ok', measured: { state: 'measured', cores: 3, memMb: 9000 } }] });
    expect(target.querySelectorAll('[data-testid="host-row"]')).toHaveLength(1);
    expect(target.querySelector('[data-testid="host-connector"]')).toBeNull();
  });

  it("attaches a row's containers under it: flagged uncapped use opens the group, each container shows its limit or no limit", () => {
    render(pair(false));
    const wsl = target.querySelector<HTMLElement>('[data-row="beagle-ab"]')!;
    const group = wsl.querySelector<HTMLElement>('[data-testid="host-containers"]')!;
    // 2.5 uncapped cores of 12 is past the 10% bar: flagged, and open without a click.
    expect(group.dataset.flagged).toBe('true');
    expect(group.querySelector('button')!.getAttribute('aria-expanded')).toBe('true');
    expect(group.querySelector('button')!.textContent).toContain('2 containers · 2.6 cores · 2.1 GB of 12 · 1 with no limit');
    const items = [...group.querySelectorAll<HTMLElement>('[data-testid="host-container"]')];
    expect(items.map((i) => i.querySelector('.name')!.textContent)).toEqual(['wp-db', 'runfast-images']);
    expect(items[0].dataset.uncapped).toBe('true');
    expect(items[0].textContent).toContain('no limit');
    expect(items[1].textContent).toContain('2 cores · 2.0 GB');
    // The Windows row has no containers.
    expect(target.querySelector('[data-row="beagle-ab-win"] [data-testid="host-containers"]')).toBeNull();
  });

  it('a quiet container group stays collapsed until opened', () => {
    const g = pair(false);
    g.rows[0].containers = containerGroup({ runtime: 'podman', measuredAtMs: NOW,
      items: [{ id: 'c', name: 'tunnel', cpuCores: 0.01, memMb: 40, uncapped: true }] }, 12, 48174);
    render(g);
    const head = target.querySelector<HTMLButtonElement>('[data-testid="host-containers"] button')!;
    expect(head.getAttribute('aria-expanded')).toBe('false');
    expect(target.querySelector('[data-testid="host-container"]')).toBeNull();
    head.click();
    flushSync();
    expect(head.getAttribute('aria-expanded')).toBe('true');
    expect(target.querySelectorAll('[data-testid="host-container"]')).toHaveLength(1);
  });

  it('compact (the dock) keeps both rows and the connector, without the booking detail', () => {
    render(pair(true), true);
    expect(target.querySelectorAll('[data-testid="host-row"]')).toHaveLength(2);
    expect(target.querySelector('[data-testid="host-connector"]')).not.toBeNull();
    expect(target.querySelector('[data-testid="host-row-booked"]')).toBeNull();
  });
});
