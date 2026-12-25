// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';

/*
 * The other half of FleetSnapshotContractTests (C#). tests/fixtures/fleet-snapshot.v1.json is what
 * the DAEMON writes for a fixed set of facts — the C# test fails when FleetAggregator's output
 * drifts from it — and this renders that same file through the store and the real panel. A field
 * the daemon renames, reshapes or stops sending therefore fails here, not in the window; the
 * hand-written fixtures the panel was first built against (fleet-fixtures.ts) cannot do that.
 */

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve: res } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(res(dirname(packagePath), pkg.module));
});

const { handlers, asked, answers } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  asked: [] as Array<{ type: string; payload: Record<string, unknown> }>,
  answers: {} as Record<string, () => Promise<unknown>>
}));
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  getConnectionStatus: () => 'connected',
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: (type: string, payload: Record<string, unknown>) => {
    asked.push({ type, payload });
    return (answers[type] ?? (async () => ({ ok: true, value: {} })))();
  }
}));

import { mount, unmount, tick } from 'svelte';
import FleetPanel from './FleetPanel.svelte';
import FleetDockLines from './FleetDockLines.svelte';
import { fleetAllocationStore } from '$lib/stores/fleet-allocation.svelte';
import { fleetLeaseStore } from '$lib/stores/fleet-leases.svelte';
import type { FleetSnapshot } from '$lib/types/fleet';

const FIXTURE = resolve(__dirname, '../../../../../../tests/fixtures/fleet-snapshot.v1.json');

function daemonSnapshot(): FleetSnapshot {
  const raw = JSON.parse(readFileSync(FIXTURE, 'utf8')) as FleetSnapshot & { $comment?: string };
  delete raw.$comment;
  return raw;
}

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

const settle = async () => {
  for (let i = 0; i < 3; i++) {
    await new Promise((r) => setTimeout(r, 0));
    await tick();
  }
};

function q<T extends Element = HTMLElement>(sel: string): T {
  const el = host!.querySelector<T>(sel);
  if (!el) throw new Error(`no ${sel}`);
  return el;
}

function render(props: Record<string, unknown> = {}) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(FleetPanel as never, { target: host, props: { onClose: vi.fn(), ...props } }) as Record<string, unknown>;
}

beforeEach(() => {
  const snap = daemonSnapshot();
  // The fixture's clock, so ages read the same on every run.
  vi.useFakeTimers({ toFake: ['Date'], now: snap.at as number });
  asked.length = 0;
  for (const k of Object.keys(answers)) delete answers[k];
  answers['fleet:status'] = async () => ({ ok: true, value: { leases: [] } });
  fleetAllocationStore.reset();
  fleetLeaseStore.reset();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  handlers.clear();
  vi.useRealTimers();
});

describe('the daemon\'s FleetSnapshot, as the Fleet panel draws it', () => {
  it('is taken by the store from the fleet:allocation reply, flattened as the GUI relays it', async () => {
    answers['fleet:allocation'] = async () => ({ ok: true, value: { ...daemonSnapshot(), correlationId: 'c-1' } });
    render();
    await settle();
    expect(fleetAllocationStore.snapshot?.instanceId).toBe('inst-contract');
    expect(fleetAllocationStore.snapshot?.rev).toBe(12);
  });

  it('is taken from a fleet:allocationChanged push, and an older rev of the same daemon is dropped', async () => {
    answers['fleet:allocation'] = async () => ({ ok: false, error: { message: 'not yet' } });
    render();
    await settle();
    const snap = daemonSnapshot();
    for (const h of handlers.get('fleet:allocationChanged') ?? []) h({ rev: snap.rev, snapshot: snap });
    await settle();
    expect(fleetAllocationStore.snapshot?.rev).toBe(12);
    for (const h of handlers.get('fleet:allocationChanged') ?? []) h({ rev: 11, snapshot: { ...snap, rev: 11, machines: [] } });
    await settle();
    expect(fleetAllocationStore.snapshot?.machines.length).toBe(4);
  });

  it('draws one card per physical host from hosts[], its surfaces, states and errors', async () => {
    answers['fleet:allocation'] = async () => ({ ok: true, value: daemonSnapshot() });
    render();
    await settle();
    const cards = [...host!.querySelectorAll<HTMLElement>('[data-testid="fleet-host"]')].map((c) => c.dataset.host);
    expect(cards).toEqual(['desk', 'buildhost3', 'basebox']);
    expect([...q('[data-host="desk"]').querySelectorAll<HTMLElement>('[data-testid="fleet-surface"]')].map((s) => s.dataset.machine))
      .toEqual(['e2e-hub', 'desk-wsl']);
    const state = (m: string) => q(`[data-machine="${m}"] [data-testid="fleet-surface-state"]`).textContent?.trim();
    expect(state('e2e-hub')).toBe('ok');
    expect(state('desk-wsl')).toBe('no tman');
    expect(state('buildhost3')).toBe('unreachable');
    expect(q('[data-machine="buildhost3"] [data-testid="fleet-surface-error"]').textContent).toContain('did not answer in time');
    expect(q('[data-host="desk"]').textContent).toContain('16 cores');
    expect(q('[data-host="desk"]').textContent).toContain('reserve');
    expect(q('[data-testid="fleet-panel-summary"]').textContent)
      .toBe('e2e-hub 1/1 agents · buildhost3 unreachable · basebox-win leased · 2 waiting');
  });

  it("draws each machine's free disk and the daemon's disk alert, and nothing where the disk is unknown", async () => {
    answers['fleet:allocation'] = async () => ({ ok: true, value: daemonSnapshot() });
    render();
    await settle();
    const disk = q('[data-host="desk"] [data-row="e2e-hub"] [data-testid="host-row-disk"]');
    expect(disk.textContent?.trim()).toBe('C:\\ 2.9 GB free');
    expect(disk.dataset.level).toBe('error');
    const icon = q('[data-host="desk"] [data-row="e2e-hub"] [data-testid="host-indicator"][data-kind="disk"]');
    expect(icon.dataset.level).toBe('error');
    expect(icon.getAttribute('aria-label')).toBe('Low drive space: C:\\ 2.9 GB free (0.6%)');
    // Unknown is not drawn as fine: no figure, no icon.
    expect(host!.querySelector('[data-row="desk-wsl"] [data-testid="host-row-disk"]')).toBeNull();
    expect(host!.querySelector('[data-host="buildhost3"] [data-testid="host-row-disk"]')).toBeNull();
    expect(host!.querySelector('[data-host="buildhost3"] [data-testid="host-indicator"][data-kind="disk"]')).toBeNull();
  });

  it('draws the cores bar from capacity, booked, the user reserve and unattributed load, and a slots bar', async () => {
    answers['fleet:allocation'] = async () => ({ ok: true, value: daemonSnapshot() });
    render();
    await settle();
    const cores = q('[data-host="desk"] [data-testid="fleet-bar"][data-resource="cores"] [role="img"]');
    expect(cores.getAttribute('aria-label')).toBe('Cores 16: e2e-hub 4, your load (reserve) 1, user reserve 1, free 10');
    expect(q('[data-host="desk"] [data-testid="fleet-bar"][data-resource="slots"]').textContent).toContain('1 / 1');
    // No capacity, no queues: nothing to draw, and no NaN anywhere.
    expect(host!.querySelector('[data-host="buildhost3"] [data-testid="fleet-bar"]')).toBeNull();
    expect(host!.textContent).not.toMatch(/NaN|undefined/);
  });

  it('lists every allocation with the actions the daemon offers, and routes Cancel by source', async () => {
    answers['fleet:allocation'] = async () => ({ ok: true, value: daemonSnapshot() });
    render({ confirmAction: () => true });
    await settle();
    const ids = [...host!.querySelectorAll<HTMLElement>('[data-testid="fleet-allocation-row"]')].map((r) => r.dataset.allocationId).sort();
    expect(ids).toEqual(['fa-gate000001', 'fa-win000001', 'h-lead', 'h-other', 'lease-1', 'r-test']);
    const gate = q('[data-allocation-id="fa-gate000001"]');
    expect(gate.textContent).toContain('Unreserve');
    expect(gate.dataset.state).toBe('waiting');
    expect(q('[data-allocation-id="h-lead"]').textContent).not.toContain('Unreserve');
    // The command line never arrived; the program name did.
    expect(q('[data-allocation-id="r-test"]').textContent).toContain('dotnet');

    q('[data-allocation-id="r-test"] [data-testid="fleet-cancel"]').click();
    await settle();
    expect(asked.find((a) => a.type === 'fleet:cancel')!.payload).toEqual({ machine: 'e2e-hub', allocationId: 'r-test', force: 'user' });
    q('[data-allocation-id="lease-1"] [data-testid="fleet-cancel"]').click();
    await settle();
    expect(asked.find((a) => a.type === 'fleet:release')!.payload).toMatchObject({ leaseId: 'lease-1' });
  });

  it('puts the agent\'s bookings under it, by session and by owner', async () => {
    answers['fleet:allocation'] = async () => ({ ok: true, value: daemonSnapshot() });
    render();
    await settle();
    const lead = q('[data-agent-id="e2e-hub/p-lead"]');
    expect(lead.querySelector('.state-ring')!.getAttribute('data-state')).toBe('working');
    expect(lead.querySelectorAll('[data-testid="fleet-agent-allocation"]').length).toBe(3);
  });

  it('draws the dock\'s line per host from usage[], with the gap the daemon left and Windows read as bookings', async () => {
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(FleetDockLines as never, { target: host, props: { snapshot: daemonSnapshot(), onOpen: vi.fn() } }) as Record<string, unknown>;
    await settle();
    const lines = [...host.querySelectorAll<HTMLElement>('[data-testid="dock-fleet-host"]')];
    expect(lines.map((l) => [l.dataset.host, l.dataset.state])).toEqual([['desk', 'no-tman'], ['buildhost3', 'unreachable'], ['basebox', 'ok']]);
    const desk = lines[0].querySelectorAll('[data-testid="fleet-sparkline"]');
    expect([...desk].map((s) => s.getAttribute('aria-label'))).toEqual(['CPU 31% now; last 30 min', 'Memory 19% now; last 30 min']);
    expect(desk[0].querySelectorAll('circle.lone')).toHaveLength(2); // minutes 26 and 28, a gap between
    expect(lines[0].getAttribute('aria-label')).toContain('agents 1 of 1');
    expect(lines[2].getAttribute('aria-label')).toContain('CPU not measured');
    expect(lines[2].textContent).not.toContain('0%');
    expect(lines[2].querySelector('[data-testid="fleet-sparkline"]')!.getAttribute('aria-label')).toMatch(/^CPU not measured now/);
    // A Windows box tman cannot measure: its figures are marked, never passed off as its whole load.
    expect(lines[2].querySelector('[data-testid="dock-fleet-partial"]')).not.toBeNull();
    expect(lines[0].querySelector('[data-testid="dock-fleet-partial"]')).toBeNull();
  });
});
