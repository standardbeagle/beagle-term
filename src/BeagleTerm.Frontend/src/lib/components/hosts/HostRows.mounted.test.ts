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

const h = vi.hoisted(() => ({ stored: null as string | null, sent: [] as Array<[string, unknown]> }));

vi.mock('$lib/stores/messages', () => ({
  send: (type: string, payload: unknown) => { h.sent.push([type, payload]); },
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (_type: string, payload: { key: string }) => ({ ok: true, value: { key: payload.key, value: h.stored } })
}));

import { mount, unmount, flushSync, tick } from 'svelte';
import HostRows from './HostRows.svelte';
import HostDetails from './HostDetails.svelte';
import { containerGroup, finishGroup, sumTotal, type HostGroupView, type HostRowView } from './host-rows';
import { hostTreeStore, HOST_TREE_PREF_KEY } from '$lib/stores/host-tree.svelte';

const NOW = Date.parse('2026-12-05T22:00:00Z');
const HOUR = 3_600_000;

function rows(winKnown: boolean): HostRowView[] {
  return [
    {
      id: 'box', name: 'box', tag: 'linux · wsl', state: 'ok', capCores: 12, capMemMb: 48174,
      measured: { state: 'measured', cores: 4.2, memMb: 12144, at: NOW - 5_000 },
      booked: { cores: 4, memMb: 6144 }, share: { fraction: 0.5, cores: 5, memMb: 28672 },
      alerts: [{ kind: 'disk', level: 'error', reason: '/ 0 MB free (0%)' }],
      containers: containerGroup({ runtime: 'docker', measuredAtMs: NOW, items: [
        { id: 'a1', name: 'wp-db', cpuCores: 2.5, memMb: 1800, uncapped: true },
        { id: 'b2', name: 'runfast-images', cpuCores: 0.1, memMb: 300, cpuLimitCores: 2, memLimitMb: 2048, uncapped: false }
      ] }, 12, 48174)
    },
    {
      id: 'box-win', name: 'box-win', tag: 'windows', state: 'ok',
      measured: winKnown
        ? { state: 'measured', cores: 8, memMb: 22048, at: NOW - 30_000 }
        : { state: 'unknown', at: NOW - 27 * HOUR, reason: "box-win's last host-load reading is too old to count" },
      booked: { cores: 1, memMb: 2048 }, share: { fraction: 0.5, cores: 5, memMb: 28672 },
      over: winKnown ? ['cores'] : undefined,
      alerts: winKnown ? [{ kind: 'cpu', level: 'warning', reason: 'over its share (cores)' }] : []
    }
  ];
}

function machine(winKnown: boolean): HostGroupView {
  const r = rows(winKnown);
  return finishGroup({ id: 'box', name: 'box', capCores: 12, capMemMb: 65536, imbalanced: winKnown, total: sumTotal(r), rows: r });
}

let target: HTMLElement;
let app: ReturnType<typeof mount> | null = null;

function render(component: typeof HostRows | typeof HostDetails, props: Record<string, unknown>) {
  target = document.createElement('div');
  document.body.appendChild(target);
  app = mount(component as typeof HostRows, { target, props: props as never });
  flushSync();
}

beforeEach(() => {
  hostTreeStore.resetForTests();
  h.stored = null;
  h.sent = [];
});

afterEach(() => {
  if (app) unmount(app);
  app = null;
  target?.remove();
});

describe('HostRows (a machine as a tree)', () => {
  it('in the panel, a machine is its total line with its work targets under it — and no supporting containers', () => {
    render(HostRows, { group: machine(true), now: NOW, place: 'panel' });
    const total = target.querySelector<HTMLElement>('[data-testid="host-total"]')!;
    expect(total.dataset.totalState).toBe('measured');
    expect(total.textContent).toBe('12.2 cores · 33.4 GB');
    const kids = [...target.querySelectorAll<HTMLElement>('[data-testid="host-row"]')];
    expect(kids.map((k) => k.dataset.row)).toEqual(['box', 'box-win']);
    // Each child: its use against its share, its share, its bookings.
    expect(kids[0].querySelector('[data-testid="host-row-measured"]')!.textContent).toBe('4.2 of 5 cores · 11.9 GB of 28.0 GB');
    expect(kids[0].querySelector('[data-testid="host-row-booked"]')!.textContent).toBe('booked 4 cores · 6.0 GB');
    expect(kids[1].dataset.over).toBe('true');
    // The containers on box are details, not rows.
    expect(target.querySelector('[data-testid="host-container"]')).toBeNull();
    expect(target.textContent).not.toContain('wp-db');
  });

  it('a machine with a target unknown shows the known sum as partial, never as the whole', () => {
    render(HostRows, { group: machine(false), now: NOW, place: 'panel' });
    const total = target.querySelector<HTMLElement>('[data-testid="host-total"]')!;
    expect(total.dataset.totalState).toBe('partial');
    expect(total.textContent).toBe('≥ 4.2 cores · 11.9 GB (partial: box-win unknown)');
    const win = target.querySelector<HTMLElement>('[data-row="box-win"]')!;
    expect(win.querySelector('[data-testid="host-row-measured"]')!.textContent).toBe('unknown (last reading 27h old)');
  });

  it('a silent target is drawn as normal and does not flag its machine; one unknown for another reason does', () => {
    const with2nd = (silent: boolean) => {
      const r = rows(false).map((x) => ({ ...x, alerts: [] }));
      r[1] = { ...r[1], state: 'unreachable', stateText: 'offline 1h 2m', error: 'did not answer in time', silent };
      return finishGroup({ id: 'box', name: 'box', imbalanced: false, total: sumTotal(r), rows: r });
    };
    const calm = (id: string) => target.querySelector(`[data-row="box-win"] [data-testid="${id}"]`)!.classList.contains('calm');
    render(HostRows, { group: with2nd(true), now: NOW, place: 'panel' });
    expect([calm('host-row-state'), calm('host-row-error')]).toEqual([true, true]);
    expect(target.querySelector<HTMLElement>('[data-testid="host-group"]')!.dataset.attention).toBeUndefined();
    unmount(app!);
    target.remove();
    render(HostRows, { group: with2nd(false), now: NOW, place: 'panel' });
    expect([calm('host-row-state'), calm('host-row-error')]).toEqual([false, false]);
    expect(target.querySelector<HTMLElement>('[data-testid="host-group"]')!.dataset.attention).toBe('true');
  });

  it("closed, it is one line that still shows its children's icons, bubbled, and a flag", () => {
    hostTreeStore.set('panel', 'box', false);
    render(HostRows, { group: machine(true), now: NOW, place: 'panel' });
    expect(target.querySelectorAll('[data-testid="host-row"]')).toHaveLength(0);
    const icons = [...target.querySelectorAll<HTMLElement>('[data-testid="host-machine"] [data-testid="host-indicator"]')];
    expect(icons.map((i) => [i.dataset.kind, i.dataset.level])).toEqual([['load', 'warning'], ['disk', 'error']]);
    expect(icons[0].title).toContain('box-win: over its share (cores)');
    expect(icons[1].title).toContain('box: / 0 MB free');
    expect(target.querySelector('[data-testid="host-flag"]')).not.toBeNull();
  });

  it('remembers open or closed per machine and place, and writes it as a UI preference', async () => {
    render(HostRows, { group: machine(true), now: NOW, place: 'panel' });
    const toggle = target.querySelector<HTMLButtonElement>('[data-testid="host-toggle"]')!;
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    toggle.click();
    flushSync();
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    expect(hostTreeStore.choice('panel', 'box')).toBe(false);
    expect(hostTreeStore.choice('dock', 'box')).toBeUndefined();
    await tick();
    await new Promise((r) => setTimeout(r, 0));
    const write = h.sent.filter(([t]) => t === 'ui:pref:set').at(-1)!;
    expect(write[1]).toEqual({ key: HOST_TREE_PREF_KEY, value: JSON.stringify({ 'panel:box': false }) });
  });

  it('a stored choice wins over the default when it loads', async () => {
    h.stored = JSON.stringify({ 'panel:box': false });
    render(HostRows, { group: machine(true), now: NOW, place: 'panel' });
    await new Promise((r) => setTimeout(r, 0));
    flushSync();
    expect(target.querySelector('[data-testid="host-toggle"]')!.getAttribute('aria-expanded')).toBe('false');
  });

  it('a machine with one target is a single line, no toggle', () => {
    const only = rows(true).slice(0, 1);
    render(HostRows, { group: finishGroup({ id: 'lone', name: 'lone', imbalanced: false, total: sumTotal(only), rows: only }), now: NOW, place: 'panel' });
    expect(target.querySelector('[data-testid="host-toggle"]')).toBeNull();
    expect(target.querySelectorAll('[data-testid="host-row"]')).toHaveLength(0);
    expect(target.querySelector('[data-testid="host-total"]')!.textContent).toBe('4.2 cores · 11.9 GB');
  });
});

describe('HostDetails', () => {
  it("shows the supporting containers with their use, limit or no limit, and their total share of the host", () => {
    render(HostDetails, { group: machine(true), now: NOW, onBack: () => {} });
    const group = target.querySelector<HTMLElement>('[data-testid="host-containers"]')!;
    expect(group.dataset.flagged).toBe('true');
    expect(group.querySelector('[data-testid="host-containers-share"]')!.textContent)
      .toBe('Supporting containers (docker): 2 containers use 2.6 cores (22% of 12) · 2.1 GB (4% of 47.0 GB)');
    const items = [...group.querySelectorAll<HTMLElement>('[data-testid="host-container"]')];
    expect(items.map((i) => i.querySelector('.name')!.textContent)).toEqual(['wp-db', 'runfast-images']);
    expect(items[0].dataset.uncapped).toBe('true');
    expect(items[0].textContent).toContain('no limit');
    expect(items[1].textContent).toContain('2 cores · 2.0 GB');
    expect(target.querySelector('[data-testid="host-details-alert"]')!.textContent).toContain('/ 0 MB free');
  });
});
