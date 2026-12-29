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

import { mount, unmount, tick, flushSync } from 'svelte';
import FleetPanel from './FleetPanel.svelte';
import FleetHostCard from './FleetHostCard.svelte';
import FleetDockLines from './FleetDockLines.svelte';
import FleetStats from './FleetStats.svelte';
import { calendarDay } from '$lib/utils/formats.svelte';
import { fixtureSnapshot, NOW } from './fleet-fixtures';
import { fleetAllocationStore } from '$lib/stores/fleet-allocation.svelte';
import { fleetLeaseStore } from '$lib/stores/fleet-leases.svelte';
import { clockText, groupHosts, machineRunCounts } from '$lib/utils/fleet-view';
import { createFleetCommandSource } from '$lib/utils/fleet-search-source';
import { humanClock } from '$lib/stores/human-clock.svelte';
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
    expect(bar.querySelector('.bar-head')!.textContent!.replace(/\s+/g, ' ').trim()).toBe('Cores booked 7 / 16');   // not the load beside them too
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

  it('opened and closed again and again, it leaves no listener, clock or fed store behind', async () => {
    const listeners = () => [...handlers.values()].reduce((n, s) => n + s.size, 0);
    const open = vi.spyOn(globalThis, 'setInterval');
    const closed = vi.spyOn(globalThis, 'clearInterval');
    render(FleetPanel, { onClose: vi.fn() });
    await settle();
    unmount(mounted!);
    mounted = null;
    const after = listeners();
    const holders = humanClock.holders;
    for (let i = 0; i < 10; i++) {
      host!.remove();
      render(FleetPanel, { onClose: vi.fn() });
      await settle();
      expect(humanClock.holders).toBeGreaterThan(holders);
      unmount(mounted!);
      mounted = null;
    }
    expect(listeners()).toBe(after);
    expect(humanClock.holders).toBe(holders);
    expect(fleetAllocationStore.live).toBe(false);
    const cleared = new Set(closed.mock.calls.map((c) => c[0]));
    expect(open.mock.results.filter((r) => !cleared.has(r.value as never))).toEqual([]);
    open.mockRestore();
    closed.mockRestore();
  });

  it('a quiet fleet’s answers touch nothing but the ages', async () => {
    render(FleetPanel, { onClose: vi.fn() });
    await settle();
    const changed: string[] = [];
    const watch = new MutationObserver((list) => {
      for (const m of list) {
        const el = (m.target.nodeType === 1 ? m.target : m.target.parentElement) as HTMLElement;
        changed.push(`${m.type} ${el.className}`);
      }
    });
    watch.observe(host!, { subtree: true, childList: true, characterData: true, attributes: true });
    for (let i = 0; i < 5; i++) {
      // The same snapshot read again, as the store's safety poll does all day.
      await fleetAllocationStore.refresh();
      await settle();
    }
    watch.disconnect();
    // The Refresh button is off while asking; nothing else may move.
    expect(changed.filter((c) => !c.includes('icon-btn'))).toEqual([]);
  });

  it('keeps drawing from the last snapshot while the daemon cannot be asked, and its rows keep their place on a push', async () => {
    render(FleetPanel, { onClose: vi.fn() });
    await settle();
    const row = q('[data-allocation-id="r1"]');
    answers['fleet:allocation'] = async () => ({ ok: false, error: { message: 'timed out' } });
    await fleetAllocationStore.refresh();
    await settle();
    expect(rowIds().length).toBeGreaterThan(0);
    const next = fixtureSnapshot();
    for (const h of handlers.get('fleet:allocationChanged') ?? []) h({ rev: next.rev + 1, snapshot: { ...next, rev: next.rev + 1 } });
    await settle();
    expect(q('[data-allocation-id="r1"]')).toBe(row);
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
    const allocations = fixtureSnapshot().allocations.map((a) => (a.id === 'r1' || a.id === 'r2' ? { ...a, group: 'test' as const } : a));
    render(FleetDockLines, { snapshot: fixtureSnapshot({ usage, allocations }), onOpen });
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
    expect(hub.querySelector('[data-testid="dock-fleet-agents"]')!.textContent).toBe('3');
    expect(hub.querySelector('[data-testid="dock-fleet-runs"]')!.textContent).toBe('1·1');
    expect(hub.getAttribute('aria-label')).toBe('hub, ok, CPU 40%, memory 50%, agents 3 of 4, 1 running, 1 waiting. Open the Fleet panel at hub');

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

  it('headings come from the same column set as every line (one grid definition), one heading per column', async () => {
    render(FleetDockLines, { snapshot: fixtureSnapshot({ usage }), onOpen: vi.fn() });
    await settle();
    const head = q('[data-testid="dock-fleet-head"]');
    const headCols = [...head.querySelectorAll<HTMLElement>('[data-col]')].map((c) => c.dataset.col);
    expect(headCols).toEqual(['cpu', 'mem', 'work', 'runs']);
    expect(new Set(headCols).size).toBe(headCols.length);
    for (const line of host!.querySelectorAll<HTMLElement>('[data-testid="dock-fleet-host"]')) {
      // A machine that does not answer has no use: its name takes those two columns.
      expect([...line.querySelectorAll<HTMLElement>(':scope > [data-col]')].map((c) => c.dataset.col))
        .toEqual(line.classList.contains('gone') ? ['work', 'runs'] : headCols);
    }
    // The percentages are text in their own cell, independent of the sparkline beside them.
    // Agents are a chip in the work cell like the run-kind chips: a count, no budget, since they run
    // from the same pool as every other run.
    const chip = q('[data-testid="dock-fleet-host"][data-host="hub"] [data-col="work"] .g-agent');
    expect(chip.textContent!.replace(/\s/g, '')).toBe('A3');
    expect(host!.querySelector('[data-col="agents"]')).toBeNull();
    const pct = q('[data-testid="dock-fleet-host"][data-host="hub"] .cpu .pct');
    expect(pct.textContent).toBe('40%');
    expect(pct.closest('[data-testid="fleet-sparkline"]')).toBeNull();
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

  it("shows each host's builds, tests and CI, rings a stalled wait, and lists the runs when expanded", async () => {
    const base = fixtureSnapshot({ usage });
    const snapshot = {
      ...base,
      hosts: (base.hosts ?? []).map((h) => h.name === 'hub' ? {
        ...h,
        runs: {
          running: { build: 0, test: 1, ci: 0, other: 0, total: 1 },
          waiting: { build: 1, test: 0, ci: 0, other: 0, total: 1 },
          oldestWaitSince: Date.now() - 20 * 60_000, attention: 'stalled' as const, stalledAfterMinutes: 15
        }
      } : h),
      allocations: base.allocations.map((a) =>
        a.id === 'r1' ? { ...a, group: 'test' as const, repo: 'beagle-term' }
        : a.id === 'r2' ? { ...a, group: 'build' as const, attention: 'stalled' as const, queuedAt: Date.now() - 20 * 60_000 }
        : a)
    };
    render(FleetDockLines, { snapshot, onOpen: vi.fn() });
    await settle();
    const hub = q('[data-testid="dock-fleet-host"][data-host="hub"]');
    expect(hub.dataset.attention).toBe('stalled');
    expect(hub.querySelector('[data-testid="dock-fleet-stalled"] .state-ring')!.getAttribute('data-state')).toBe('stalled');
    expect(hub.querySelector('[data-testid="dock-fleet-work"]')!.textContent!.replace(/\s+/g, '')).toBe('T1+120m');   // T1 running; +1 waiting, the longest 20m
    expect(hub.getAttribute('aria-label')).toContain('builds, tests and CI: 1 test running; 1 build waiting, the longest 20m');
    // basebox has no runs the daemon grouped: no disclosure, no ring.
    const ab = q('[data-testid="dock-fleet-host"][data-host="basebox"]');
    expect(ab.dataset.attention).toBe('');
    expect(host!.querySelectorAll('[data-testid="dock-fleet-expand"]')).toHaveLength(1);
    expect(host!.querySelector('[data-testid="dock-fleet-runlist"]')).toBeNull();

    const expand = q<HTMLButtonElement>('[data-testid="dock-fleet-expand"]');
    expect(expand.getAttribute('aria-expanded')).toBe('false');
    expand.click();
    await settle();
    expect(expand.getAttribute('aria-expanded')).toBe('true');
    const runs = [...host!.querySelectorAll<HTMLElement>('[data-testid="dock-fleet-run"]')];
    expect(runs.map((r) => [r.dataset.run, r.dataset.state, r.dataset.group, r.dataset.attention])).toEqual([
      ['r2', 'waiting', 'build', 'stalled'], ['r1', 'running', 'test', '']
    ]);
    expect(runs[0].querySelector('.when')!.textContent).toBe('waiting 20m');
    expect(runs[1].querySelector('.run-label')!.textContent).toBe('fleet-panel');
    expect(runs[1].querySelector('.repo')!.textContent).toBe('beagle-term');
    expect(runs[1].querySelector('.cost')!.textContent).toBe('4c 6.0 GB');
    expand.click();
    await settle();
    expect(host!.querySelector('[data-testid="dock-fleet-runlist"]')).toBeNull();
  });

  it('says so when the snapshot has no machines', async () => {
    render(FleetDockLines, { snapshot: fixtureSnapshot({ machines: [], hosts: [] }), onOpen: vi.fn() });
    await settle();
    expect(q('[data-testid="dock-fleet-line"]').textContent).toBe('No machines yet');
  });
});

describe('FleetStats (the efficiency view)', () => {
  const day = (date: string, runs: number, p90?: number) => ({
    date, runs, kinds: { build: runs }, failures: 0, cpuHours: runs, wallHours: runs, bookedCoreHours: runs * 2,
    waited: runs, waitP50Seconds: p90 === undefined ? undefined : 0, waitP90Seconds: p90, capacityCores: 32, usedCores: 1, utilisation: 0.25
  });
  // cancelled: ended while queued; its own column. The fleet's faults apart from verdicts (failing tests, the work's
  // result), with failures from before runs were classified shown as "+N?", never as fleet faults.
  const total = { ...day('', 30, 600), date: '', failures: 3, cancelled: 4, fleetFaults: 1, infraFailureRate: 0.05,
    infraCauses: { 'queue-timeout': 1 }, verdicts: 6, unclassifiedFailures: 2, bookedOverUsedCores: 2.04, unknown: 7, unmeasuredCoreHours: 9.5, unmeasuredRuns: 3, otherMayBeHolds: 12 };

  it("asks the daemon for its days and draws its answer: the trend, the chart and a row per host", async () => {
    answers['fleet:stats'] = async () => ({ ok: true, value: {
      days: 2, from: '2026-12-03', to: '2026-12-04', timeZone: 'UTC', at: NOW,
      hosts: [{ host: 'buildhost3', machines: ['buildhost3'], capacityCores: 32, days: [day('2026-12-03', 10, 60), day('2026-12-04', 20, 600)], total }],
      fleet: { host: 'fleet', machines: ['buildhost3'], capacityCores: 32, days: [day('2026-12-03', 10, 60), day('2026-12-04', 20, 600)], total },
      trend: { verdict: 'not-enough-data', windowDays: 0 },
      collection: [{ machine: 'buildhost3', attemptedAt: NOW, error: 'tman: unknown flag --all', counted: 0, behind: true },
        { machine: 'mac', collectedAt: NOW - 3 * 3_600_000, attemptedAt: NOW - 3 * 3_600_000, counted: 9, behind: true },
        { machine: 'fine', collectedAt: NOW, attemptedAt: NOW, counted: 9 }],
      storedHours: 12, retentionDays: 400
    } });
    render(FleetStats, { days: 2 });
    await settle();
    expect(asked.find((a) => a.type === 'fleet:stats')!.payload).toEqual({ days: 2 });
    expect(q('[data-testid="fleet-stats-trend"]').dataset.verdict).toBe('not-enough-data');
    expect(q('[data-testid="fleet-stats-chart"]').querySelectorAll('rect.bar')).toHaveLength(2);
    // Days are the reader's to read: never the wire's "2026-12-03".
    expect(q('[data-testid="fleet-stats"]').textContent).not.toContain('2026-12-0');
    expect(q('[data-testid="fleet-stats-chart"]').querySelector('title')!.textContent).toBe(`${calendarDay('2026-12-03')}: 10 runs`);
    const rows = [...host!.querySelectorAll<HTMLElement>('[data-testid="fleet-stats-host"]')];
    expect(rows.map((r) => [...r.querySelectorAll('td')].map((td) => td.textContent))).toEqual([
      ['buildhost3', '15', '30', '0s', '10m', '–', '25%', '2x', '1+2? (5%)', '6', '4'],
      ['All hosts', '15', '30', '0s', '10m', '–', '25%', '2x', '1+2? (5%)', '6', '4']
    ]);
    expect(q('[data-testid="fleet-stats-unknown"]').textContent!.trim()).toBe('7 runs ended without an exit status anybody saw: neither passed nor failed.');
    expect(q('[data-testid="fleet-stats-unmeasured"]').textContent!.replace(/\s+/g, ' ').trim())
      .toBe('9.5 of the 60 booked core-hours are 3 runs whose CPU tman cannot see (Windows jobs booked from WSL): not in Used or Booked.');
    expect(q('[data-testid="fleet-stats-holds"]').textContent!.trim())
      .toBe("Up to 12 of the 30 runs may be containers' holds, not work: hours counted before those were left out.");
    const faults = q('[data-testid="fleet-stats-faults"]');
    expect(faults.title).toBe('queue-timeout 1');
    expect(faults.classList.contains('has-faults')).toBe(true);
    // Before the figures, not after them: a total that leaves machines out is read as the fleet's.
    const missing = q('[data-testid="fleet-stats-missing"]');
    expect(missing.textContent!.replace(/\s+/g, ' ').trim())
      .toBe('Missing recent work: buildhost3 (tman: unknown flag --all; never read); mac (last read 3h 0m ago)');
    expect(missing.compareDocumentPosition(q('[data-testid="fleet-stats-hosts"]')) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it('shows how busy the machines are now beside the day, and names what is unknown or left out', async () => {
    const one = (name: string, over: Record<string, unknown>) => ({ host: name, machines: [name], capacityCores: 8, days: [day('2026-12-04', 1)], total: day('', 1), ...over });
    answers['fleet:stats'] = async () => ({ ok: true, value: {
      days: 1, from: '2026-12-04', to: '2026-12-04', timeZone: 'UTC', at: NOW,
      hosts: [one('buildhost3', { busy: { state: 'measured', cores: 20.04, capacityCores: 32, share: 0.6263, at: NOW - 9_000 } }),
        one('buildhost4', { busy: { state: 'unknown', reason: 'its last reading is too old to count' } }),
        one('basehub', { busy: { state: 'measured', cores: 4, capacityCores: 8, share: 0.5 }, leftOut: 'the hub' })],
      fleet: { host: 'fleet', machines: [], capacityCores: 40, days: [{ ...day('2026-12-04', 3), utilisation: 0.31, underWayRuns: 2, underWayUnmeasured: 1 }], total: day('', 3),
        busy: { state: 'measured', cores: 20.04, capacityCores: 32, share: 0.6263, at: NOW - 9_000, reason: 'buildhost4 (its last reading is too old to count)' } },
      trend: { verdict: 'steady', windowDays: 0 }, collection: [], storedHours: 1, retentionDays: 400
    } });
    render(FleetStats, { days: 1 });
    await settle();
    const text = (id: string) => q(`[data-testid="${id}"]`).textContent!.replace(/\s+/g, ' ').trim();
    expect(text('fleet-stats-busy')).toBe("Busy now: 63% (20 of 32 cores, Windows and WSL together, read 9s ago) — tman's runs today, on average: 31%, 2 under way included");
    expect(text('fleet-stats-busy-unknown')).toBe('Not known now: buildhost4 (its last reading is too old to count)');
    expect(text('fleet-stats-left-out')).toBe('Not in the share: basehub (the hub)');
    expect(text('fleet-stats-under-way-unmeasured')).toContain('1 more under way whose CPU tman cannot see');
    expect([...host!.querySelectorAll('[data-testid="fleet-stats-now"]')].map((td) => td.textContent)).toEqual(['63%', 'unknown', '50%', '63%']);
  });

  it('says so when the answer carries no history (an older daemon)', async () => {
    render(FleetStats, {});
    await settle();
    expect(host!.textContent).toContain('Could not read the run history: the daemon sent no run history');
  });
});

describe('what the snapshot leaves out', () => {
  it('says how many bookings were not sent, and whose clock is wrong', async () => {
    const snap = fixtureSnapshot({ allocationsOmitted: 400 });
    snap.machines[0].clockAheadSeconds = 3 * 3600;
    snap.machines[2].noCoresWhy = "basebox has 11 of the machine's 16 cores";
    answers['fleet:allocation'] = async () => ({ ok: true, value: snap });
    render(FleetPanel, { onClose: vi.fn() });
    await settle();
    expect(q('[data-testid="fleet-allocations"] .count').textContent).toBe(`${snap.allocations.length} of ${snap.allocations.length}, and 400 more not listed here`);
    expect(q('[data-machine="hub"] [data-testid="fleet-surface-clock"]').textContent).toBe('its clock is 3h 0m ahead; the times here are corrected');
    expect(q('[data-machine="basebox-win"] [data-testid="fleet-surface-no-cores"]').textContent).toBe("no cores to give now: basebox has 11 of the machine's 16 cores");
  });
});

describe('a machine that does not answer', () => {
  const MIN = 60_000;
  const down = (over: Record<string, unknown>) => fixtureSnapshot({
    machines: fixtureSnapshot().machines.map((m) => (m.name === 'buildhost3' ? { ...m, polledAt: NOW - 5_000, ...over } : m))
  });
  const show = async (over: Record<string, unknown>) => {
    vi.setSystemTime(NOW);
    const snap = down(over);
    answers['fleet:allocation'] = async () => ({ ok: true, value: snap });
    render(FleetPanel, { onClose: vi.fn() });
    await settle();
    return [...host!.querySelectorAll<HTMLElement>('[data-testid="fleet-surface"]')].find((x) => x.dataset.machine === 'buildhost3')!;
  };

  it('says since when it is offline, and never that it was read a moment ago', async () => {
    const el = await show({ downSince: NOW - 62 * MIN, answeredAt: NOW - 63 * MIN });
    expect(el.querySelector('[data-testid="fleet-surface-state"]')!.textContent).toBe(`offline since ${clockText(NOW - 62 * MIN, NOW)} (1h 2m)`);
    expect(el.textContent).toContain('last tried 5s ago');
    expect(q('[data-testid="fleet-panel-summary"]').textContent).toContain('buildhost3 offline 1h 2m');
  });

  it('keeps the runs it had, as waiting for it and never as live', async () => {
    const lastSeenAt = NOW - 63 * MIN;
    const el = await show({ state: 'unreachable', downSince: NOW - 62 * MIN, answeredAt: lastSeenAt, away: { lastSeenAt, omitted: 3, runs: [
      { id: 'r1', state: 'running', kind: 'test', name: 'unit-tests', repo: 'shop' },
      { id: 'r2', state: 'waiting', kind: 'build' }
    ] } });
    const lines = [...el.querySelectorAll('[data-testid="fleet-surface-away"] li')].map((l) => l.textContent!.replace(/\s+/g, ' ').trim());
    expect(lines).toEqual([
      `unit-tests · shop was running on buildhost3, last seen ${clockText(lastSeenAt, NOW)}`,
      `r2 waiting for buildhost3, last seen ${clockText(lastSeenAt, NOW)}`,
      'and 3 more'
    ]);
    expect(host!.querySelector('[data-allocation="r1"]')).toBeNull();
  });

  it('gives its dock line the room its use would take, so the name is not cut to a letter', async () => {
    render(FleetDockLines, { snapshot: down({ downSince: NOW - 62 * MIN, answeredAt: NOW - 63 * MIN }), onOpen: vi.fn() });
    await settle();
    const line = (h: string) => q(`[data-testid="dock-fleet-host"][data-host="${h}"]`);
    expect(line('buildhost3').classList.contains('gone')).toBe(true);
    expect(line('buildhost3').querySelector('[data-col="cpu"]')).toBeNull();
    expect(line('basebox').classList.contains('gone')).toBe(false);
    expect(line('basebox').querySelector('[data-col="cpu"]')).not.toBeNull();
  });

  // Off or out of reach is normal; a machine the daemon has no way to ask (no downSince) is a fault of the setup.
  const REASONS: Array<[string, Record<string, unknown>, boolean]> = [
    ['silent', { downSince: NOW - 62 * MIN, answeredAt: NOW - 63 * MIN, error: 'did not answer in time' }, true],
    ['impossible to ask', { error: 'the inventory gives no ssh or wsl target for it' }, false]
  ];
  it.each(REASONS)('its card is neutral only when it is merely silent: %s', async (_, over, neutral) => {
    const el = await show(over);
    expect(el.querySelector('[data-testid="fleet-surface-state"]')!.classList.contains('silent')).toBe(neutral);
    expect(el.querySelector('[data-testid="fleet-surface-error"]')!.classList.contains('calm')).toBe(neutral);
  });

  it.each(REASONS)('its dock line is neutral only when it is merely silent: %s', async (_, over, neutral) => {
    render(FleetDockLines, { snapshot: down(over), onOpen: vi.fn() });
    await settle();
    const marks = [...q('[data-testid="dock-fleet-host"][data-host="buildhost3"]').querySelectorAll('.state-unreachable')];
    expect(marks.map((x) => x.classList.contains('silent'))).toEqual([neutral, neutral]);
  });

  it('says so of one that never answered', async () => {
    const el = await show({ downSince: NOW - 10 * MIN });
    expect(el.querySelector('[data-testid="fleet-surface-state"]')!.textContent).toBe('offline, no answer yet in 10m');
  });

  it('says how old the figures of a stale one are', async () => {
    const el = await show({ state: 'stale', polledAt: NOW - 40_000, downSince: NOW - 20_000, answeredAt: NOW - 40_000 });
    expect(el.querySelector('[data-testid="fleet-surface-state"]')!.textContent).toBe('not answering, shown as of 40s ago');
  });

  it('keeps the plain word for a daemon that does not say since when', async () => {
    const el = await show({});
    expect(el.querySelector('[data-testid="fleet-surface-state"]')!.textContent).toBe('unreachable');
  });
});

describe('a session server that stopped answering', () => {
  it('says the view is not current, since when and why, in the panel and in the dock', async () => {
    render(FleetPanel, { onClose: vi.fn() });
    await settle();
    expect(host!.querySelector('[data-testid="fleet-not-current"]')).toBeNull();
    answers['fleet:allocation'] = async () => ({ ok: false, error: new Error('the session server did not answer') });
    q<HTMLButtonElement>('button[aria-label="Refresh"]').click();
    await settle();
    expect(q('[data-testid="fleet-not-current"]').textContent!.replace(/\s+/g, ' ').trim())
      .toMatch(/^Not current: the session server has not answered for \d+s \(the session server did not answer\)\. Below is what it said last\.$/);
    unmount(mounted!);
    host!.remove();
    render(FleetDockLines, { snapshot: fleetAllocationStore.snapshot, onOpen: vi.fn() });
    await settle();
    expect(q('[data-testid="dock-fleet-not-current"]').textContent).toContain('not current');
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
