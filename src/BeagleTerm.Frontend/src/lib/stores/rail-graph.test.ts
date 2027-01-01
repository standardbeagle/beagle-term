// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// The graph's effects and deriveds must really run: force Svelte's client build, and the client
// `svelte/reactivity` (its server build's SvelteMap is a plain Map that notifies nobody).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});

import { flushSync } from 'svelte';
import { SvelteMap } from 'svelte/reactivity';
import { createRailGraph, type ChatSlotLike, type RailGraph, type RailGraphSources } from './rail-graph.svelte';
import type { DesktopLike, InterruptionLike, TaskLike, ConnectionStateLike } from './rail-cells';
import type { TurnFacts } from '$lib/utils/rail-nodes';
import type { DaemonActivity } from './process-activity.svelte';

/**
 * Fake sources with the app's reactivity shape: the coarse stores are one box each (replaced
 * whole), the per-key ones are keyed maps.
 */
function fakeSources() {
  const box = new SvelteMap<string, unknown>([
    ['desktops', [] as DesktopLike[]],
    ['tasks', {} as Record<string, TaskLike[]>],
    ['panels', new Map()],
    ['interruptions', [] as InterruptionLike[]],
    ['connections', new Map<string, ConnectionStateLike>()]
  ]);
  const turns = new SvelteMap<string, TurnFacts[]>();
  const slots = new SvelteMap<string, ChatSlotLike[]>();
  const activity = new SvelteMap<string, { state: DaemonActivity; since: number }>();
  const failures = new SvelteMap<string, { exit?: number; reason: string }>();
  const reads = { desktops: 0, tasks: 0, panels: 0, interruptions: 0, connections: 0 };
  const sources: RailGraphSources = {
    desktops: () => { reads.desktops++; return box.get('desktops') as DesktopLike[]; },
    hostOf: () => ({ key: 'local', label: null }),
    tasksByDesktop: () => { reads.tasks++; return box.get('tasks') as Record<string, TaskLike[]>; },
    panelsByDesktop: () => { reads.panels++; return box.get('panels') as Map<string, never[]>; },
    interruptions: () => { reads.interruptions++; return box.get('interruptions') as InterruptionLike[]; },
    stillLost: () => true,
    connectionStates: () => { reads.connections++; return box.get('connections') as Map<string, ConnectionStateLike>; },
    olderServer: () => false,
    turns: () => turns.entries(),
    chatSlots: () => slots.entries(),
    activity: () => activity.entries(),
    failures: () => failures.entries()
  };
  return { box, turns, slots, activity, failures, reads, sources };
}

function desktop(id: string, processes: string[] = [`${id}-sh`], name = id): DesktopLike {
  return {
    id,
    name,
    processes: processes.map((p) => ({ id: p, type: 'powershell' as const, name: p, command: 'pwsh', state: 'running' as const }))
  };
}

function slot(id: string, over: Partial<ChatSlotLike['session']> = {}, owner: string | null = null): ChatSlotLike {
  return {
    id,
    kind: 'claude',
    ownerProcessId: owner,
    session: { sessionId: `s-${id}`, isConnected: true, isProcessing: false, blockedOnUser: false, init: null, ...over }
  };
}

let graph: RailGraph | null = null;
afterEach(() => {
  graph?.dispose();
  graph = null;
});

function setup(desktops: DesktopLike[]) {
  const f = fakeSources();
  f.box.set('desktops', desktops);
  graph = createRailGraph(f.sources);
  graph.sync(desktops.map((d) => d.id));
  flushSync();
  return f;
}

/** Counters after `act`, minus before. */
function delta(g: RailGraph, act: () => void) {
  const passes = { ...g.counters.passes };
  const writes = { ...g.counters.writes };
  const derivations = new Map(g.counters.derivations);
  act();
  flushSync();
  const d = <K extends string>(now: Record<K, number>, then: Record<K, number>) =>
    Object.fromEntries(Object.entries(now).map(([k, v]) => [k, (v as number) - then[k as K]]).filter(([, v]) => v !== 0));
  return {
    passes: d(g.counters.passes, passes),
    writes: d(g.counters.writes, writes),
    derivations: Object.fromEntries(
      [...g.counters.derivations].map(([k, v]) => [k, v - (derivations.get(k) ?? 0)]).filter(([, v]) => v !== 0)
    )
  };
}

describe('rail graph: construction', () => {
  it('seeds its cells synchronously, so the first read already has children', () => {
    const f = fakeSources();
    f.box.set('desktops', [desktop('d1', ['a', 'b'])]);
    graph = createRailGraph(f.sources);
    graph.sync(['d1']);
    // No flush: the cells were written in the constructor, before any effect ran.
    expect(graph.nodesOf('d1').map((n) => n.key)).toEqual(['process:a', 'process:b']);
  });

  it('answers an unknown desktop with nothing rather than throwing', () => {
    setup([desktop('d1')]);
    expect(graph!.nodesOf('nope')).toEqual([]);
    expect(graph!.aggregateOf('nope').total).toBe(0);
  });
});

describe('rail graph: the derivation budget (§2.5)', () => {
  it('a write to one desktop runs one structure pass, one cell write and that desktop’s derivation only', () => {
    const f = setup([desktop('d1'), desktop('d2'), desktop('d3')]);
    const [d1, d2, d3] = f.box.get('desktops') as DesktopLike[];
    const r = delta(graph!, () => f.box.set('desktops', [{ ...d1, name: 'renamed' }, d2, d3]));
    expect(r.passes).toEqual({ structure: 1 });
    expect(r.writes).toEqual({ structure: 1 });
    expect(r.derivations).toEqual({ d1: 1 });
  });

  it('a structure pass reads desktops, session managers and connections through ONE splitter: a connection change is a hosts pass, not a structure pass', () => {
    const f = setup([desktop('d1')]);
    const r = delta(graph!, () => f.box.set('connections', new Map([['wsl:U', { state: 'connected' as const }]])));
    expect(r.passes).toEqual({ hosts: 1 });
    expect(r.writes).toEqual({ hosts: 1 });
    // No node on d1 is on that host.
    expect(r.derivations).toEqual({});
  });

  it('a coarse write that changes nothing writes no cell and wakes no desktop', () => {
    const f = setup([desktop('d1'), desktop('d2')]);
    const r = delta(graph!, () => f.box.set('desktops', (f.box.get('desktops') as DesktopLike[]).map((d) => ({ ...d }))));
    expect(r.passes).toEqual({ structure: 1 });
    expect(r.writes).toEqual({});
    expect(r.derivations).toEqual({});
  });

  it('a chat slot added to one desktop is one chats pass and wakes only that desktop', () => {
    const f = setup([desktop('d1'), desktop('d2')]);
    const r = delta(graph!, () => f.slots.set('d2', [slot('c1')]));
    expect(r.passes).toEqual({ chats: 1 });
    expect(r.writes).toEqual({ chats: 1 });
    expect(r.derivations).toEqual({ d2: 1 });
    expect(graph!.nodesOf('d2').map((n) => n.key)).toEqual(['process:d2-sh', 'agent:c1']);
    const gone = delta(graph!, () => f.slots.delete('d2'));
    expect(gone.derivations).toEqual({ d2: 1 });
  });

  it("a chat slot's own process reaches its row, the shell that opened it stays its owner", () => {
    const f = setup([desktop('d1')]);
    delta(graph!, () => f.slots.set('d1', [{ ...slot('c1', {}, 'd1-sh'), processId: 'agent-1' }]));
    const node = graph!.nodesOf('d1').find((n) => n.key === 'agent:c1');
    expect(node).toMatchObject({ kind: 'agent', ownerProcessId: 'd1-sh', processId: 'agent-1' });
  });

  it('a chat that waits on its card needs the user, and names the card’s poster only while nothing else holds it up', () => {
    const f = setup([desktop('d1')]);
    const waits = (over: Partial<ChatSlotLike['session']>) => {
      delta(graph!, () => f.slots.set('d1', [{ ...slot('c1', { blockedOnUser: true, pendingInputRequest: { question: 'Where?' }, ...over }), kind: 'acp' }]));
      return graph!.nodesOf('d1').find((n) => n.key === 'agent:c1');
    };
    expect(waits({})).toMatchObject({ status: 'needs', cardAskerId: 'acp-s-c1' });
    const asked = waits({ providerNeedsInput: true });
    expect(asked).toMatchObject({ status: 'needs' });
    expect(asked).not.toHaveProperty('cardAskerId');
    expect(waits({ pendingInputRequest: null, providerNeedsInput: true })).not.toHaveProperty('cardAskerId');
  });

  it('a task write to one desktop is one tasks pass and that desktop’s derivation', () => {
    const f = setup([desktop('d1'), desktop('d2')]);
    const t: TaskLike = { id: 't', title: 't', branch: 'b', ownerProcessId: 'd1-sh', hostKey: 'local', workerId: null, workerKey: null, status: { dirty: 0, untracked: 0 } };
    const r = delta(graph!, () => f.box.set('tasks', { d1: [t] }));
    expect(r.passes).toEqual({ tasks: 1 });
    expect(r.writes).toEqual({ tasks: 1 });
    expect(r.derivations).toEqual({ d1: 1 });
  });

  it('an interruption is filed under its owner’s desktop and wakes only that one', () => {
    const f = setup([desktop('d1'), desktop('d2')]);
    const r = delta(graph!, () => f.box.set('interruptions', [{ id: 'i', reason: 'daemon-restarted', ownerProcessId: 'd2-sh', sessionIds: [] }]));
    expect(r.passes).toEqual({ interruptions: 1 });
    expect(r.derivations).toEqual({ d2: 1 });
    expect(graph!.nodesOf('d2')[0].status).toBe('lost');
  });

  it('a process moving desktops re-files its interruption without a second interruptions effect run', () => {
    const f = setup([desktop('d1', ['a']), desktop('d2', ['b'])]);
    f.box.set('interruptions', [{ id: 'i', reason: 'held-elsewhere', ownerProcessId: 'a', sessionIds: [] }]);
    flushSync();
    expect(graph!.aggregateOf('d1').needs).toBe(1);
    f.box.set('desktops', [desktop('d1', []), desktop('d2', ['b', 'a'])]);
    flushSync();
    expect(graph!.aggregateOf('d1').needs).toBe(0);
    expect(graph!.aggregateOf('d2').needs).toBe(1);
  });

  it('activity on one process wakes only its desktop', () => {
    const f = setup([desktop('d1'), desktop('d2')]);
    const r = delta(graph!, () => f.activity.set('d1-sh', { state: 'needs-input', since: 5 }));
    expect(r.passes).toEqual({ activity: 1 });
    expect(r.derivations).toEqual({ d1: 1 });
    expect(graph!.aggregateOf('d1').needs).toBe(1);
  });
});

describe('rail graph: acceptance (§2.5)', () => {
  it('keeps aggregates live with no reader on screen (another lens selected, the rail collapsed)', () => {
    const f = setup([desktop('d1')]);
    // Nothing in this test reads nodesOf between the write and the check: only the graph's own
    // standing reader keeps the derivation running.
    f.slots.set('d1', [slot('c', { blockedOnUser: true })]);
    flushSync();
    expect(graph!.counters.derivations.get('d1')).toBeGreaterThanOrEqual(2);
    expect(graph!.aggregateOf('d1')).toMatchObject({ total: 2, needs: 1 });
  });

  it('a lens switch builds no nodes: reading again derives nothing', () => {
    setup([desktop('d1'), desktop('d2')]);
    const before = new Map(graph!.counters.derivations);
    graph!.nodesOf('d1');
    graph!.nodesOf('d2');
    graph!.aggregateOf('d1');
    flushSync();
    expect(graph!.counters.derivations).toEqual(before);
  });

  it('a removed desktop disposes its entry, and its cells are deleted by the splitter only', () => {
    const f = setup([desktop('d1'), desktop('d2')]);
    expect(graph!.entryIds).toEqual(['d1', 'd2']);
    f.box.set('desktops', [desktop('d1')]);
    graph!.sync(['d1']);
    flushSync();
    expect(graph!.entryIds).toEqual(['d1']);
    expect(graph!.counters.entriesDisposed).toBe(1);
    expect(graph!.nodesOf('d2')).toEqual([]);
    // Writes to the removed desktop's per-key sources wake nothing.
    const r = delta(graph!, () => f.slots.set('d2', [slot('x')]));
    expect(r.derivations).toEqual({});
  });

  it('sync([]) disposes every entry', () => {
    setup([desktop('d1'), desktop('d2')]);
    graph!.sync([]);
    expect(graph!.entryIds).toEqual([]);
    expect(graph!.counters.entriesDisposed).toBe(2);
  });

  it('keeps an unchanged child the same object across a sibling’s change', () => {
    const f = setup([desktop('d1', ['a'])]);
    const shell = graph!.nodesOf('d1')[0];
    f.slots.set('d1', [slot('c')]);
    flushSync();
    expect(graph!.nodesOf('d1')[0]).toBe(shell);
  });

  it('lists the remote hosts a desktop runs on, once each, the same list until they change (host notes)', () => {
    const f = fakeSources();
    f.sources.hostOf = (p) => (p.id.startsWith('ssh') ? { key: 'u@h:22', label: 'h' } : p.id.startsWith('wsl') ? { key: 'Ubuntu', label: null } : { key: 'local', label: null });
    f.box.set('desktops', [desktop('d1', ['sh', 'ssh1', 'wsl1', 'ssh2'])]);
    graph = createRailGraph(f.sources);
    graph.sync(['d1']);
    flushSync();
    const hosts = graph.hostsOf('d1');
    expect(hosts).toEqual([{ key: 'u@h:22', label: 'h' }, { key: 'Ubuntu', label: null }]);
    // A change that leaves the hosts alone keeps the list.
    f.box.set('desktops', [desktop('d1', ['sh', 'ssh1', 'wsl1', 'ssh2'], 'renamed')]);
    flushSync();
    expect(graph.hostsOf('d1')).toBe(hosts);
    f.box.set('desktops', [desktop('d1', ['sh'])]);
    flushSync();
    expect(graph.hostsOf('d1')).toEqual([]);
    expect(graph.hostsOf('nope')).toEqual([]);
  });

  it('summarises what is running for a close (B6a)', () => {
    const f = setup([desktop('d1')]);
    f.slots.set('d1', [slot('a', { isProcessing: true }), slot('b', { blockedOnUser: true })]);
    flushSync();
    expect(graph!.closeSummary('d1')).toEqual({ live: { agent: 1 }, blocked: { agent: 1 } });
    expect(graph!.closeSummary('nope')).toBeNull();
  });
});

describe('rail graph: relayed per-key sources', () => {
  it('a command starting on one idle desktop wakes that desktop only', () => {
    const f = setup([desktop('d1'), desktop('d2'), desktop('d3')]);
    const r = delta(graph!, () => f.turns.set('d2', [{ workKey: 'cmd:d2-sh:1', executionId: '1', processId: 'd2-sh', command: 'ls', startedAt: 1, pty: false }]));
    expect(r.passes).toEqual({ turns: 1 });
    expect(r.writes).toEqual({ turns: 1 });
    expect(r.derivations).toEqual({ d2: 1 });
    expect(graph!.nodesOf('d2').map((n) => n.key)).toEqual(['process:d2-sh', 'terminal:cmd:d2-sh:1']);
    const ended = delta(graph!, () => f.turns.delete('d2'));
    expect(ended.derivations).toEqual({ d2: 1 });
  });

  it("an inline terminal's first activity wakes only its desktop", () => {
    const f = setup([desktop('d1'), desktop('d2')]);
    f.turns.set('d1', [{ workKey: 'pty:dp9', executionId: 'x', processId: 'd1-sh', command: 'vim', startedAt: 1, pty: true }]);
    flushSync();
    const r = delta(graph!, () => f.activity.set('dp9', { state: 'needs-input', since: 3 }));
    expect(r.derivations).toEqual({ d1: 1 });
    expect(graph!.aggregateOf('d1').needs).toBe(1);
  });

  it("a shell's failed command is carried on its row and wakes only its desktop", () => {
    const f = setup([desktop('d1'), desktop('d2')]);
    const r = delta(graph!, () => f.failures.set('d2-sh', { exit: 1, reason: 'complete' }));
    expect(r.derivations).toEqual({ d2: 1 });
    const shell = graph!.nodesOf('d2')[0];
    expect(shell.kind === 'process' && shell.lastFailure).toEqual({ exit: 1, reason: 'complete' });
  });
});
