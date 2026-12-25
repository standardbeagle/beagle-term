// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL queue view; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { asked, answers } = vi.hoisted(() => ({
  asked: [] as Array<{ type: string; payload: Record<string, unknown> }>,
  answers: {} as Record<string, () => Promise<unknown>>
}));
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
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
import FleetQueueView from './FleetQueueView.svelte';
import FleetQueueAlert from './FleetQueueAlert.svelte';
import type { FleetAllocation, FleetSnapshot } from '$lib/types/fleet';

const NOW = Date.now();
const min = 60_000;
let mounted: Record<string, unknown> | null = null;

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  asked.length = 0;
  for (const k of Object.keys(answers)) delete answers[k];
  document.body.innerHTML = '';
});

const settle = async () => {
  for (let i = 0; i < 3; i++) {
    await new Promise((r) => setTimeout(r, 0));
    await tick();
  }
};

function run(id: string, over: Partial<FleetAllocation> = {}): FleetAllocation {
  return {
    id, machine: 'build-a', kind: 'build', state: 'waiting', source: 'tman', queuedAt: NOW - 10 * min,
    actions: ['cancel', 'start-now', 'prio'], priority: 0, ...over
  };
}

const snapshot: FleetSnapshot = {
  rev: 1, instanceId: 'i', agents: [],
  machines: [{ name: 'build-a', role: 'runner', state: 'ok', host: 'build-a', trustMode: 'observe' }],
  allocations: [
    run('w-false', { repo: 'proj-a', name: 'cargo build', bottleneck: 'false', measuredSince: NOW - 4 * min, estimatedStartAt: NOW + 6 * min, predictedWallSeconds: 300 }),
    run('w-short', { repo: 'proj-a', name: 'make', bottleneck: 'shortage', waitReason: 'memory full', priority: -2, startNowAt: NOW - min, waitingOn: 'memory pressure' }),
    run('w-old', { repo: 'proj-b', name: 'old', actions: ['cancel'], priority: undefined })
  ]
};

function render(component: unknown, props: Record<string, unknown>) {
  const host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(component as never, { target: host, props }) as Record<string, unknown>;
  return host;
}

describe('FleetQueueView', () => {
  it('offers no project priority for a folder: tman finds a project by its name, which these runs do not carry', async () => {
    const host = render(FleetQueueView, {
      snapshot: { ...snapshot, allocations: [run('w-folder', { repo: 'proj-a', repoIsFolder: true, name: 'make' }), run('w-named', { repo: 'proj-a', name: 'make' })] },
      now: NOW, confirmAction: () => true, onNotice: () => {}
    });
    await tick();
    const [folder, named] = ['folder proj-a', 'proj-a'].map((r) => host.querySelector(`[data-repo="${r}"]`)!);
    expect(folder.querySelector('.project-name')?.textContent).toBe('folder proj-a');
    expect(folder.querySelector('[data-testid="fleet-project-prio-down"]')).toBeNull();
    expect(named.querySelector('[data-testid="fleet-project-prio-down"]')).not.toBeNull();
  });

  it('shows each project’s waiters with wait, badge, prediction, priority, start-now status and the trust modes', async () => {
    const host = render(FleetQueueView, { snapshot, now: NOW, confirmAction: () => true, onNotice: () => {} });
    await tick();
    const projects = [...host.querySelectorAll<HTMLElement>('[data-testid="fleet-queue-project"]')];
    expect(projects.map((p) => p.dataset.repo)).toEqual(['proj-a', 'proj-b']);
    const f = host.querySelector('[data-allocation-id="w-false"]')!;
    expect(f.querySelector('[data-testid="fleet-queue-badge"]')?.textContent).toBe('False bottleneck');
    expect(f.querySelector('[data-testid="fleet-queue-waited"]')?.textContent).toBe('waited 10m');
    expect(f.querySelector('[data-testid="fleet-queue-predicted"]')?.textContent).toBe('starts in ~6m · runs ~5m');
    const s = host.querySelector('[data-allocation-id="w-short"]')!;
    expect(s.querySelector('[data-testid="fleet-queue-badge"]')?.textContent).toBe('Short of room');
    expect(s.querySelector('[data-testid="fleet-run-prio"]')?.textContent).toBe('-2');
    expect(s.querySelector('[data-testid="fleet-queue-start-status"]')?.textContent).toBe('start-now asked · waiting on memory pressure');
    // What the daemon does not offer is not shown.
    const old = host.querySelector('[data-allocation-id="w-old"]')!;
    expect(old.querySelector('[data-testid="fleet-start-now"]')).toBeNull();
    expect(old.querySelector('[data-testid="fleet-prio-up"]')).toBeNull();
    expect(host.querySelector('[data-testid="fleet-trust-mode"]')?.getAttribute('data-mode')).toBe('observe');
  });

  it('Start now explains first, sends nothing when declined, and fleet:startNow when confirmed; it reports what it still waits on', async () => {
    const questions: string[] = [];
    let yes = false;
    const notices: Array<string | null> = [];
    const host = render(FleetQueueView, {
      snapshot, now: NOW, confirmAction: (q: string) => { questions.push(q); return yes; }, onNotice: (t: string | null) => notices.push(t)
    });
    await tick();
    const button = host.querySelector<HTMLButtonElement>('[data-allocation-id="w-false"] [data-testid="fleet-start-now"]')!;
    button.click();
    await settle();
    expect(questions[0]).toContain('pressure guard');
    expect(asked.some((a) => a.type === 'fleet:startNow')).toBe(false);

    yes = true;
    answers['fleet:startNow'] = async () => ({ ok: true, value: { changed: [{ id: 'w-false' }], waitingOn: 'memory floor' } });
    button.click();
    await settle();
    expect(asked.find((a) => a.type === 'fleet:startNow')!.payload).toEqual({ machine: 'build-a', allocationId: 'w-false' });
    expect(notices.at(-1)).toContain('still waits on memory floor');
  });

  it('moves a run up or down one step, and a whole project after asking', async () => {
    let yes = true;
    const host = render(FleetQueueView, { snapshot, now: NOW, confirmAction: () => yes, onNotice: () => {} });
    await tick();
    host.querySelector<HTMLButtonElement>('[data-allocation-id="w-short"] [data-testid="fleet-prio-up"]')!.click();
    await settle();
    expect(asked.find((a) => a.type === 'fleet:prio')!.payload).toEqual({ machine: 'build-a', allocationId: 'w-short', priority: -1 });

    asked.length = 0;
    yes = false;
    const proj = host.querySelector('[data-repo="proj-a"]')!;
    proj.querySelector<HTMLButtonElement>('[data-testid="fleet-project-prio-down"]')!.click();
    await settle();
    expect(asked).toEqual([]);
    yes = true;
    answers['fleet:prio'] = async () => ({ ok: true, value: { changed: [], future: true } });
    proj.querySelector<HTMLButtonElement>('[data-testid="fleet-project-prio-down"]')!.click();
    await settle();
    // proj-a's waiters are at 0 and -2: most of them say 0, so one step down is -1.
    expect(asked.find((a) => a.type === 'fleet:prio')!.payload).toEqual({ repo: 'proj-a', priority: -1 });
  });

  it('shows the daemon’s refusal', async () => {
    const notices: Array<string | null> = [];
    answers['fleet:prio'] = async () => ({ ok: false, error: { message: 'That run is not waiting any more: it started, or it ended' } });
    const host = render(FleetQueueView, { snapshot, now: NOW, confirmAction: () => true, onNotice: (t: string | null) => notices.push(t) });
    await tick();
    host.querySelector<HTMLButtonElement>('[data-allocation-id="w-false"] [data-testid="fleet-prio-down"]')!.click();
    await settle();
    expect(notices.at(-1)).toBe('That run is not waiting any more: it started, or it ended');
  });
});

describe('FleetQueueView under real conditions', () => {
  const many = (n: number, over: (i: number) => Partial<FleetAllocation> = () => ({})): FleetSnapshot => ({
    ...snapshot, allocations: Array.from({ length: n }, (_, i) => run(`w${i}`, { repo: 'proj-a', name: `job ${i}`, queuedAt: NOW - (n - i) * min, ...over(i) }))
  });
  const rows = (host: HTMLElement) => [...host.querySelectorAll<HTMLElement>('[data-testid="fleet-queue-run"]')];

  it('draws the first of a long queue, every false bottleneck with them, and the rest on "Show all"', async () => {
    const host = render(FleetQueueView, { snapshot: many(300, (i) => (i === 299 ? { bottleneck: 'false' } : {})), now: NOW, confirmAction: () => true, onNotice: () => {} });
    await tick();
    expect(rows(host)).toHaveLength(20);
    expect(rows(host).at(-1)!.dataset.allocationId).toBe('w299');
    expect(host.textContent).toContain('300 waiting');
    const all = host.querySelector<HTMLButtonElement>('[data-testid="fleet-queue-show-all"]')!;
    expect(all.textContent?.trim()).toBe('Show all 300');
    all.click();
    await tick();
    expect(rows(host)).toHaveLength(300);
    all.click();
    await tick();
    expect(rows(host)).toHaveLength(20);
  });

  it('says whose queue is old and whose is unknown, and never that nothing waits anywhere', async () => {
    const machines = [
      ...snapshot.machines,
      { name: 'tablet-a', role: 'runner', state: 'stale', polledAt: NOW - 3 * min, error: 'did not answer in time' },
      { name: 'tablet-b', role: 'runner', state: 'unreachable', error: 'timed out' }
    ];
    const props = { now: NOW, confirmAction: () => true, onNotice: () => {} };
    const host = render(FleetQueueView, { ...props, snapshot: { ...snapshot, machines, allocations: [run('w-tab', { machine: 'tablet-a', repo: 'proj-a', actions: ['cancel'], waitReason: 'memory full' })] } });
    await tick();
    expect(host.querySelector('[data-testid="fleet-queue-stale"]')!.textContent).toBe('tablet-a is not answering: its queue as of 3m ago');
    expect(host.querySelector('[data-testid="fleet-queue-unknown"]')!.textContent).toContain('tablet-b');
    expect(rows(host)[0].classList.contains('quiet-run')).toBe(true);
    expect(rows(host)[0].querySelector('button')).toBeNull();
    expect(rows(host)[0].querySelector('[data-testid="fleet-queue-wait-reason"]')!.textContent).toBe('memory full');
    unmount(mounted!);
    mounted = null;
    const empty = render(FleetQueueView, { ...props, snapshot: { ...snapshot, machines, allocations: [] } });
    await tick();
    expect(empty.querySelector('[data-testid="fleet-queue-empty"]')!.textContent).toBe('Nothing is waiting on the machines that answer.');
  });

  it('draws a row from the least a daemon can send', async () => {
    const bare = { id: 'w', machine: 'build-a', kind: 'other', state: 'waiting', source: 'tman' } as FleetAllocation;
    const host = render(FleetQueueView, { snapshot: { rev: 1, instanceId: 'i', agents: [], machines: [], allocations: [bare] }, now: NOW, confirmAction: () => true, onNotice: () => {} });
    await tick();
    expect(rows(host)).toHaveLength(1);
    expect(host.querySelector('[data-testid="fleet-queue-badge"]')).toBeNull();
    expect(host.textContent).not.toMatch(/NaN|undefined|null/);
  });
});

describe('FleetQueueAlert', () => {
  it('a false-bottleneck notice starts the listed runs now, after explaining', async () => {
    const opened: Array<[string, string | null]> = [];
    const host = render(FleetQueueAlert, {
      notice: { kind: 'false-bottleneck', host: 'build-a' }, text: 'build-a: 1 run could start now', snapshot,
      confirmAction: () => true, onOpenQueue: (h: string, p: string | null) => opened.push([h, p])
    });
    await tick();
    const start = host.querySelector<HTMLButtonElement>('[data-testid="fleet-queue-alert-start"]')!;
    expect(start.textContent?.trim()).toBe('Start now (1)');
    start.click();
    await settle();
    const sent = asked.filter((a) => a.type === 'fleet:startNow');
    expect(sent.map((a) => a.payload.allocationId)).toEqual(['w-false']);
    host.querySelector<HTMLButtonElement>('[data-testid="fleet-queue-alert-open"]')!.click();
    expect(opened).toEqual([['build-a', null]]);
  });

  it('a shortage notice opens the queue at the project with the most waiting', async () => {
    const opened: Array<[string, string | null]> = [];
    const host = render(FleetQueueAlert, {
      notice: { kind: 'shortage', host: 'build-a' }, text: 'build-a is short of memory', snapshot,
      confirmAction: () => true, onOpenQueue: (h: string, p: string | null) => opened.push([h, p])
    });
    await tick();
    expect(host.querySelector('[data-testid="fleet-queue-alert-start"]')).toBeNull();
    const open = host.querySelector<HTMLButtonElement>('[data-testid="fleet-queue-alert-open"]')!;
    expect(open.textContent?.trim()).toBe("Open proj-a's queue");
    open.click();
    expect(opened).toEqual([['build-a', 'proj-a']]);
  });
});

describe('the queue notice in the post card', () => {
  it('registers for the state review’s queue notices only, and draws the banner under one', async () => {
    const { registerQueueNoticeExtra } = await import('./fleet-queue-notices');
    const { postExtrasFor } = await import('$lib/utils/post-extras');
    const FleetQueueNoticeExtra = (await import('./FleetQueueNoticeExtra.svelte')).default;
    const off = registerQueueNoticeExtra();
    const post = { key: 'state-review-false-bottleneck-build-a', title: 'build-a: 1 run could start now' } as never;
    expect(postExtrasFor(post)).toEqual([FleetQueueNoticeExtra]);
    expect(postExtrasFor({ key: 'build' } as never)).toEqual([]);
    off();

    const host = render(FleetQueueNoticeExtra, { post });
    await settle();
    const alert = host.querySelector<HTMLElement>('[data-testid="fleet-queue-alert"]')!;
    expect(alert.dataset.kind).toBe('false-bottleneck');
    expect(alert.dataset.host).toBe('build-a');
    expect(asked.some((a) => a.type === 'fleet:allocation')).toBe(true);
  });
});
