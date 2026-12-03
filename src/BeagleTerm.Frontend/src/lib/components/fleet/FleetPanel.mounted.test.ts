// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL panel against a typed snapshot; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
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
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: (type: string, payload: Record<string, unknown>) => {
    asked.push({ type, payload });
    return (answers[type] ?? (async () => ({ ok: true, value: {} })))();
  }
}));

import { mount, unmount, tick, flushSync } from 'svelte';
import FleetPanel from './FleetPanel.svelte';
import FleetHostCard from './FleetHostCard.svelte';
import FleetDockLines from './FleetDockLines.svelte';
import { fixtureSnapshot, NOW } from './fleet-fixtures';
import { fleetAllocationStore } from '$lib/stores/fleet-allocation.svelte';
import { fleetLeaseStore } from '$lib/stores/fleet-leases.svelte';
import { groupHosts, machineRunCounts } from '$lib/utils/fleet-view';
import { createFleetCommandSource } from '$lib/utils/fleet-search-source';
import type { SearchHit } from '$lib/utils/search-sources';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function render(component: unknown, props: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(component as never, { target: host, props }) as Record<string, unknown>;
  return host;
}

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

function rowIds(): string[] {
  return [...host!.querySelectorAll<HTMLElement>('[data-testid="fleet-allocation-row"]')].map((r) => r.dataset.allocationId!);
}

function choose(testId: string, value: string) {
  const sel = q<HTMLSelectElement>(`[data-testid="${testId}"]`);
  sel.value = value;
  sel.dispatchEvent(new Event('change', { bubbles: true }));
  flushSync();
}

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'], now: NOW });
  asked.length = 0;
  for (const k of Object.keys(answers)) delete answers[k];
  answers['fleet:allocation'] = async () => ({ ok: true, value: fixtureSnapshot() });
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

describe('FleetPanel', () => {
  it('asks the daemon on open and draws a card per physical host, every machine state with its error', async () => {
    render(FleetPanel, { onClose: vi.fn() });
    await settle();
    expect(asked.some((a) => a.type === 'fleet:allocation')).toBe(true);

    const cards = [...host!.querySelectorAll<HTMLElement>('[data-testid="fleet-host"]')].map((c) => c.dataset.host);
    expect(cards).toEqual(['hub', 'basebox', 'buildhost3', 'basebox2-win', 'mac']);
    const ab = q('[data-host="basebox"]');
    expect([...ab.querySelectorAll<HTMLElement>('[data-testid="fleet-surface"]')].map((s) => s.dataset.machine))
      .toEqual(['basebox', 'basebox-win']);
    expect(ab.querySelector('[data-testid="fleet-exclusive"]')).not.toBeNull();

    const state = (m: string) => q(`[data-machine="${m}"] [data-testid="fleet-surface-state"]`).textContent?.trim();
    expect(state('hub')).toBe('ok');
    expect(state('buildhost3')).toBe('unreachable');
    expect(state('basebox2-win')).toBe('no tman');
    expect(state('mac')).toBe('stale');
    expect(q('[data-machine="buildhost3"] [data-testid="fleet-surface-error"]').textContent).toContain('timed out');
    expect(q('[data-machine="basebox2-win"] [data-testid="fleet-surface-error"]').textContent).toContain('tman not found');
    expect(q('[data-machine="mac"]').textContent).toContain('10m ago');

    expect(q('[data-testid="fleet-panel-summary"]').textContent).toContain('hub 3/4 agents');
  });

  it('draws budget bars with a labelled segment per surface, the reserve and unattributed load', async () => {
    render(FleetPanel, { onClose: vi.fn() });
    await settle();
    const bar = q('[data-host="basebox"] [data-testid="fleet-bar"][data-resource="cores"]');
    const kinds = [...bar.querySelectorAll<HTMLElement>('.track .seg')].map((s) => s.dataset.kind);
    expect(kinds).toEqual(['surface', 'surface', 'reserve-used', 'unattributed', 'free']);
    const img = bar.querySelector('[role="img"]')!;
    expect(img.getAttribute('aria-label')).toBe(
      'Cores 16: basebox 3, basebox-win 4, your load (reserve) 2, unattributed 1, free 6');
    expect((bar.querySelectorAll<HTMLElement>('.track .seg')[1]).style.width).toBe('25%');
    expect(q('[data-host="hub"] [data-testid="fleet-bar"][data-resource="slots"]').textContent).toContain('3 / 4');
    expect(host!.querySelector('[data-host="buildhost3"] [data-testid="fleet-bar"]')).toBeNull();
  });

  it('filters the allocations table and sorts by a column header', async () => {
    render(FleetPanel, { onClose: vi.fn() });
    await settle();
    expect(rowIds()).toEqual(['r2', 'a1', 'r1', 'r3', 'l1', 'r4']);

    choose('fleet-filter-machine', 'hub');
    expect(rowIds()).toEqual(['r2', 'a1', 'r1', 'r4']);
    choose('fleet-filter-state', 'running');
    expect(rowIds()).toEqual(['r1']);
    choose('fleet-filter-machine', '');
    choose('fleet-filter-state', '');
    choose('fleet-filter-agent', 'daemon');
    expect(rowIds()).toEqual(['r2', 'r3', 'l1']);
    choose('fleet-filter-agent', '');
    choose('fleet-filter-kind', 'e2e');
    expect(rowIds()).toEqual(['r3', 'l1']);
    choose('fleet-filter-kind', '');

    const coresHeader = [...host!.querySelectorAll('th')].find((th) => th.textContent?.includes('Cores'))!;
    coresHeader.querySelector('button')!.click();
    flushSync();
    expect(coresHeader.getAttribute('aria-sort')).toBe('ascending');
    coresHeader.querySelector('button')!.click();
    flushSync();
    expect(coresHeader.getAttribute('aria-sort')).toBe('descending');
    expect(rowIds().slice(0, 2)).toEqual(['r1', 'r2']);

    // Labels are chips; the exited run offers nothing.
    expect(q('[data-allocation-id="r1"]').textContent).toContain('repo=beagle-term');
    expect(q('[data-allocation-id="r4"]').querySelector('[data-testid="fleet-cancel"]')).toBeNull();
  });

  it('asks before cancelling, naming the run, its agent and its machine, and sends force "user"', async () => {
    const confirmAction = vi.fn(() => false);
    render(FleetPanel, { onClose: vi.fn(), confirmAction });
    await settle();
    q('[data-allocation-id="r1"] [data-testid="fleet-cancel"]').click();
    expect(confirmAction).toHaveBeenCalledWith(expect.stringMatching(/"gate".*agent fleet-panel.*on hub/));
    expect(asked.some((a) => a.type === 'fleet:cancel')).toBe(false);

    confirmAction.mockReturnValue(true);
    answers['fleet:cancel'] = async () => ({ ok: false, error: { message: 'Refused: not-yours' } });
    q('[data-allocation-id="r1"] [data-testid="fleet-cancel"]').click();
    await settle();
    expect(asked.find((a) => a.type === 'fleet:cancel')!.payload).toEqual({ machine: 'hub', allocationId: 'r1', force: 'user' });
    expect(q('[data-testid="fleet-notice"]').textContent).toContain('Refused: not-yours');
  });

  it('nests subagents under their agent with an activity ring, and focuses an agent through the window', async () => {
    const onFocusAgent = vi.fn((a: { id: string }) => a.id === 'g1');
    render(FleetPanel, { onClose: vi.fn(), onFocusAgent });
    await settle();
    const g1 = q('[data-agent-id="g1"]');
    expect(g1.querySelector('[data-agent-id="g2"]')).not.toBeNull();
    expect(g1.querySelector('.state-ring')!.getAttribute('data-state')).toBe('working');
    expect(q('[data-agent-id="g2"] .state-ring').getAttribute('data-state')).toBe('needs-input');
    expect(g1.querySelector('.runs')!.querySelectorAll('[data-testid="fleet-agent-allocation"]').length).toBe(2);

    (g1.querySelector('.agent-name') as HTMLButtonElement).click();
    expect(onFocusAgent).toHaveBeenCalledWith(expect.objectContaining({ id: 'g1' }));
    (q('[data-agent-id="g3"] .agent-name') as HTMLButtonElement).click();
    flushSync();
    expect(q('[data-agent-id="g3"]').textContent).toContain('Not shown in this window');
    // No terminal to show: not offered.
    expect((q('[data-agent-id="g2"] .agent-name') as HTMLButtonElement).disabled).toBe(true);
  });

  it('lists runner worktrees read-only with the prune command to copy, and the leases with Release', async () => {
    answers['fleet:status'] = async () => ({ ok: true, value: { leases: [{
      id: 'l1', target: 'win-e2e', resource: 'basebox-win', kind: 'win-e2e', state: 'held', reason: 'e2e',
      holder: { host: 'local', processId: 'p-3', name: 'daemon' }, requestedAt: NOW - 1000, grantedAt: NOW - 500,
      expiresAt: NOW + 60_000, position: 0 }] } });
    const confirmAction = vi.fn(() => true);
    render(FleetPanel, { onClose: vi.fn(), confirmAction });
    await settle();
    const wt = q('[data-testid="fleet-worktrees"][data-machine="basebox"]');
    expect(wt.textContent).toContain('fleet-panel');
    expect(wt.textContent).toContain('30h');
    expect(wt.textContent).toContain('live');
    expect(wt.querySelector('button')).toBeNull();
    expect(q('[data-testid="fleet-prune-command"]').textContent).toBe('fleet-run prune --host basebox');

    q('[data-testid="fleet-panel-lease"] button').click();
    await settle();
    expect(confirmAction).toHaveBeenCalledWith(expect.stringContaining('Release basebox-win from daemon'));
    expect(asked.find((a) => a.type === 'fleet:release')!.payload).toEqual({ leaseId: 'l1' });
  });

  it('is a labelled modal dialog that starts focus on Close and closes on Escape', async () => {
    const onClose = vi.fn();
    render(FleetPanel, { onClose });
    await settle();
    const dialog = q('[role="dialog"]');
    expect(dialog.getAttribute('aria-modal')).toBe('true');
    expect(document.getElementById(dialog.getAttribute('aria-labelledby')!)?.textContent).toBe('Fleet');
    expect(document.activeElement?.getAttribute('aria-label')).toBe('Close fleet panel');
    for (const b of host!.querySelectorAll('button')) {
      expect((b.textContent?.trim() || b.getAttribute('aria-label') || '').length).toBeGreaterThan(0);
    }
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    expect(onClose).toHaveBeenCalled();
  });

  it('says why when the daemon cannot report the fleet', async () => {
    answers['fleet:allocation'] = async () => ({ ok: false, error: { message: 'Unknown method fleet.allocation' } });
    render(FleetPanel, { onClose: vi.fn() });
    await settle();
    expect(q('[data-testid="fleet-empty"]').textContent).toContain('Unknown method fleet.allocation');
  });

  it('follows a pushed snapshot', async () => {
    render(FleetPanel, { onClose: vi.fn() });
    await settle();
    const next = fixtureSnapshot({ rev: 8, allocations: [] });
    for (const h of handlers.get('fleet:allocationChanged') ?? []) h({ rev: 8, snapshot: next });
    flushSync();
    expect(rowIds()).toEqual([]);
    expect(host!.textContent).toContain('Nothing is booked anywhere.');
  });
});

describe('FleetHostCard reserve', () => {
  it('books a hold through onReserve and shows the daemon’s refusal', async () => {
    const snap = fixtureSnapshot();
    const group = groupHosts(snap).find((g) => g.name === 'hub')!;
    const onReserve = vi.fn(async () => 'over budget');
    render(FleetHostCard, { group, now: NOW, counts: (m: string) => machineRunCounts(snap, m), onReserve });
    q('[data-machine="hub"] .fleet-btn').click();
    flushSync();
    const form = q<HTMLFormElement>('form.reserve');
    const queue = form.querySelector<HTMLSelectElement>('select')!;
    queue.value = 'agents';
    queue.dispatchEvent(new Event('change', { bubbles: true }));
    const inputs = form.querySelectorAll<HTMLInputElement>('input');
    inputs[1].value = '2';
    inputs[1].dispatchEvent(new Event('input', { bubbles: true }));
    inputs[3].value = 'review';
    inputs[3].dispatchEvent(new Event('input', { bubbles: true }));
    flushSync();
    form.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }));
    await settle();
    expect(onReserve).toHaveBeenCalledWith({
      machine: 'hub', queue: 'agents', kind: 'other', cores: undefined, memMb: 2048, slots: undefined, reason: 'review'
    });
    expect(q('[role="alert"]').textContent).toContain('over budget');
  });
});

describe('Fleet command', () => {
  it('offers "Fleet" in the go-to overlay for its words, and opens the panel', () => {
    const open = vi.fn();
    const source = createFleetCommandSource(open);
    const signal = new AbortController().signal;
    const ask = (query: string) => source.search({ query, project: null, signal }) as SearchHit[];
    const hits = ask('fle');
    expect(hits).toHaveLength(1);
    expect(ask('slots')).toHaveLength(1);
    expect(ask('git')).toHaveLength(0);
    const activate = hits[0].activate!;
    if (activate.to === 'call') activate.run();
    expect(open).toHaveBeenCalled();
  });
});

describe('FleetDockLines (the dock\'s fleet section)', () => {
  const gaps = (n: number) => Array<number | null>(n).fill(null);
  const usage = {
    start: NOW - 29 * 60_000, step: 60_000,
    hosts: [
      { name: 'hub', cpu: [...gaps(26), 20, null, 35, 40], mem: [...gaps(28), 55, 50], cpuNow: 40, memNow: 50, nowAt: NOW - 1_000 },
      { name: 'basebox', cpu: [...gaps(29), 130], mem: [...gaps(29), 70], cpuNow: 130, memNow: 70, nowAt: NOW - 4_000 }
    ],
    machines: []
  };

  it('draws ONE line per physical host with its state, cpu and memory sparklines, agents and runs', async () => {
    const onOpen = vi.fn();
    render(FleetDockLines, { snapshot: fixtureSnapshot({ usage }), onOpen });
    await settle();
    const lines = [...host!.querySelectorAll<HTMLElement>('[data-testid="dock-fleet-host"]')];
    expect(lines.map((l) => [l.dataset.host, l.dataset.state])).toEqual([
      ['hub', 'ok'], ['basebox', 'ok'], ['buildhost3', 'unreachable'], ['basebox2-win', 'no-tman'], ['mac', 'stale']
    ]);

    const hub = lines[0];
    const sparks = [...hub.querySelectorAll('[data-testid="fleet-sparkline"]')].map((s) => s.getAttribute('aria-label'));
    expect(sparks).toEqual(['CPU 40% now; last 30 min', 'Memory 50% now; last 30 min']);
    // The gap at minute 27 breaks the line: two runs, never one bridging it.
    const path = hub.querySelector('[data-testid="fleet-sparkline"] path')!.getAttribute('d')!;
    expect(path.split('M').filter(Boolean)).toHaveLength(1);
    expect(hub.querySelectorAll('[data-testid="fleet-sparkline"]')[0].querySelectorAll('circle.lone')).toHaveLength(1);
    expect(hub.querySelector('[data-testid="dock-fleet-agents"]')!.textContent).toBe('3/4');
    expect(hub.querySelector('[data-testid="dock-fleet-runs"]')!.textContent).toBe('2·1');
    expect(hub.getAttribute('aria-label')).toBe('hub, ok, CPU 40%, memory 50%, agents 3 of 4, 2 running, 1 waiting. Open the Fleet panel at hub');

    // Over capacity: the scale widens, a dashed 100% line is drawn and the name says so.
    const ab = lines[1].querySelector('[data-testid="fleet-sparkline"]')!;
    expect(ab.getAttribute('aria-label')).toBe('CPU 130% now, over capacity; last 30 min');
    expect(ab.querySelector('line.cap')).not.toBeNull();

    // A host that cannot be reached says so in words, and why on hover; it has no sparklines yet.
    const buildhost3 = lines[2];
    expect(buildhost3.textContent).toContain('unreachable');
    expect(buildhost3.title).toContain('buildhost3: ssh: connect to host buildhost3 port 22: timed out');
    expect(buildhost3.querySelector('[data-testid="fleet-sparkline"]')).toBeNull();
  });

  it('opens the Fleet panel at a host from its line, by click or keyboard, and at the whole fleet from Open', async () => {
    const onOpen = vi.fn();
    render(FleetDockLines, { snapshot: fixtureSnapshot({ usage }), onOpen });
    await settle();
    const ab = q<HTMLButtonElement>('[data-testid="dock-fleet-host"][data-host="basebox"]');
    expect(ab.tagName).toBe('BUTTON'); // Enter and Space activate it, and Tab reaches it
    ab.click();
    expect(onOpen).toHaveBeenLastCalledWith('basebox');
    q<HTMLButtonElement>('[data-testid="dock-fleet-open"]').click();
    expect(onOpen).toHaveBeenLastCalledWith();
  });

  it('says so when the snapshot has no machines', async () => {
    render(FleetDockLines, { snapshot: fixtureSnapshot({ machines: [], hosts: [] }), onOpen: vi.fn() });
    await settle();
    expect(q('[data-testid="dock-fleet-line"]').textContent).toBe('No machines yet');
  });
});

describe('FleetPanel opened at a host', () => {
  it('brings that host\'s card forward and gives it the focus', async () => {
    render(FleetPanel, { onClose: vi.fn(), focusHost: 'mac' });
    await settle();
    // The card exists only once the snapshot arrives; reopen now that the store holds it.
    if (mounted) unmount(mounted);
    host!.remove();
    render(FleetPanel, { onClose: vi.fn(), focusHost: 'mac' });
    await settle();
    const card = q('[data-testid="fleet-host"][data-host="mac"]');
    expect(card.dataset.focused).toBe('true');
    expect(document.activeElement).toBe(card);
    expect(host!.querySelectorAll('[data-focused]')).toHaveLength(1);
  });
});
