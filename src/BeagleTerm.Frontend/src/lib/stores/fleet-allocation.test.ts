// @vitest-environment happy-dom
import { describe, it, expect, vi, beforeEach } from 'vitest';

// The fleet allocation mirror: asked on start, pushed by fleet:allocationChanged, newer rev wins,
// a new daemon instance starts over; the user's acts send what the contract says.
const handlers = new Map<string, (p: unknown) => void>();
const asked: Array<{ type: string; payload: Record<string, unknown> }> = [];
let answers: Record<string, () => Promise<unknown>> = {};

vi.mock('./messages', () => ({
  on: (type: string, h: (p: unknown) => void) => {
    handlers.set(type, h);
    return () => handlers.delete(type);
  },
  send: vi.fn(),
  onConnectionChange: () => () => {},
  discardQueued: vi.fn()
}));
vi.mock('./rpc', () => ({
  tryRequest: (type: string, payload: Record<string, unknown>) => {
    asked.push({ type, payload });
    return (answers[type] ?? (async () => ({ ok: true, value: {} })))();
  }
}));

const { fleetAllocationStore, fleetPanel } = await import('./fleet-allocation.svelte');
const { pageUse, UNUSED_AFTER_MS } = await import('./page-use');
const { fixtureSnapshot } = await import('$lib/components/fleet/fleet-fixtures');

const tick = () => new Promise((r) => setTimeout(r, 0));
const push = (rev: number, instanceId = 'inst-a') =>
  handlers.get('fleet:allocationChanged')!({ rev, snapshot: fixtureSnapshot({ rev, instanceId }) });

describe('fleetAllocationStore', () => {
  beforeEach(() => {
    asked.length = 0;
    answers = {};
    fleetAllocationStore.reset();
  });

  it('asks fleet:allocation once for any number of viewers, follows pushes, and stops listening with the last', async () => {
    answers['fleet:allocation'] = async () => ({ ok: true, value: fixtureSnapshot({ rev: 3 }) });
    const stopA = fleetAllocationStore.start();
    const stopB = fleetAllocationStore.start();
    await tick();
    expect(asked.filter((a) => a.type === 'fleet:allocation')).toHaveLength(1);
    expect(fleetAllocationStore.snapshot?.rev).toBe(3);
    expect(fleetAllocationStore.available).toBe(true);

    push(4);
    expect(fleetAllocationStore.snapshot?.rev).toBe(4);
    stopA();
    expect(handlers.has('fleet:allocationChanged')).toBe(true);
    stopB();
    expect(handlers.has('fleet:allocationChanged')).toBe(false);
  });

  it('says whether the fleet is open, and says so at once when it opens beside a viewer that shows its lines', async () => {
    const reads = () => asked.filter((a) => a.type === 'fleet:allocation').map((a) => a.payload.watching);
    const stopLines = fleetAllocationStore.start();
    await tick();
    expect(reads()).toEqual([false]);
    const stopPanel = fleetAllocationStore.start({ watching: true });
    await tick();
    expect(reads().at(-1)).toBe(true);
    stopPanel();
    stopPanel();
    await fleetAllocationStore.refresh();
    expect(reads().at(-1)).toBe(false);
    stopLines();
  });

  it('lines in a window nobody uses ask once a minute and count for nobody; the open fleet and the first touch count again', async () => {
    vi.useFakeTimers();
    const reads = () => asked.filter((a) => a.type === 'fleet:allocation').map((a) => a.payload.looking !== false);
    const stopUse = pageUse.start();
    const stopLines = fleetAllocationStore.start();
    try {
      await vi.advanceTimersByTimeAsync(UNUSED_AFTER_MS);
      asked.length = 0;
      await vi.advanceTimersByTimeAsync(10 * 60_000);
      expect(reads()).toEqual(Array(10).fill(false));
      push(9);   // what the daemon pushes is still taken
      expect(fleetAllocationStore.snapshot?.rev).toBe(9);

      const stopPanel = fleetAllocationStore.start({ watching: true });
      asked.length = 0;
      await vi.advanceTimersByTimeAsync(3 * 60_000);
      expect(reads()).toEqual([true, true, true]);
      stopPanel();

      asked.length = 0;
      window.dispatchEvent(new Event('pointermove'));
      await vi.advanceTimersByTimeAsync(0);
      expect(reads()).toEqual([true]);
    } finally {
      stopLines();
      stopUse();
      vi.useRealTimers();
    }
  });

  it('a first touch while an ask for nobody is on its way is followed by one that counts', async () => {
    vi.useFakeTimers();
    const stopUse = pageUse.start();
    const stopLines = fleetAllocationStore.start();
    try {
      await vi.advanceTimersByTimeAsync(UNUSED_AFTER_MS);
      let answer!: () => void;
      answers['fleet:allocation'] = () => new Promise((r) => { answer = () => r({ ok: true, value: fixtureSnapshot({ rev: 3 }) }); });
      asked.length = 0;
      await vi.advanceTimersByTimeAsync(60_000);
      expect(asked.map((a) => a.payload.looking)).toEqual([false]);
      window.dispatchEvent(new Event('pointermove'));
      answer();
      await vi.advanceTimersByTimeAsync(0);
      expect(asked.map((a) => a.payload.looking)).toEqual([false, undefined]);
      answer();
      await vi.advanceTimersByTimeAsync(0);
      expect(asked).toHaveLength(2);
    } finally {
      stopLines();
      stopUse();
      vi.useRealTimers();
    }
  });

  it('says since when it could not be asked, until it can', async () => {
    answers['fleet:allocation'] = async () => ({ ok: true, value: fixtureSnapshot({ rev: 3 }) });
    const stop = fleetAllocationStore.start();
    await tick();
    expect(fleetAllocationStore.unanswered).toBeNull();
    answers['fleet:allocation'] = async () => ({ ok: false, error: new Error('the session server did not answer') });
    const before = Date.now();
    await fleetAllocationStore.refresh();
    const first = fleetAllocationStore.unanswered!;
    expect(first.error).toBe('the session server did not answer');
    expect(first.since).toBeGreaterThanOrEqual(before);
    vi.setSystemTime(before + 60_000);
    await fleetAllocationStore.refresh();
    expect(fleetAllocationStore.unanswered!.since).toBe(first.since);   // since the first, not the last
    expect(fleetAllocationStore.snapshot).not.toBeNull();               // what it had stays on show
    answers['fleet:allocation'] = async () => ({ ok: true, value: fleetAllocationStore.snapshot });
    await fleetAllocationStore.refresh();
    expect(fleetAllocationStore.unanswered).toBeNull();
    vi.useRealTimers();
    stop();
  });

  it('takes a push as an answer', async () => {
    answers['fleet:allocation'] = async () => ({ ok: true, value: fixtureSnapshot({ rev: 3 }) });
    const stop = fleetAllocationStore.start();
    await tick();
    answers['fleet:allocation'] = async () => ({ ok: false, error: new Error('gone') });
    await fleetAllocationStore.refresh();
    const next = fixtureSnapshot({ rev: fleetAllocationStore.snapshot!.rev + 1 });
    handlers.get('fleet:allocationChanged')!({ rev: next.rev, snapshot: next });
    expect(fleetAllocationStore.unanswered).toBeNull();
    stop();
  });

  it('drops a push or reply that is not newer than what it holds', async () => {
    fleetAllocationStore.apply(fixtureSnapshot({ rev: 10 }));
    expect(fleetAllocationStore.apply(fixtureSnapshot({ rev: 9 }))).toBe(false);
    expect(fleetAllocationStore.apply(fixtureSnapshot({ rev: 10 }))).toBe(false);
    expect(fleetAllocationStore.snapshot?.rev).toBe(10);

    // A reply that was in flight while a newer push landed must not roll the view back.
    answers['fleet:allocation'] = async () => ({ ok: true, value: fixtureSnapshot({ rev: 8 }) });
    await fleetAllocationStore.refresh();
    expect(fleetAllocationStore.snapshot?.rev).toBe(10);
    expect(fleetAllocationStore.apply(fixtureSnapshot({ rev: 11 }))).toBe(true);
  });

  it('a quiet fleet’s answer moves only the clock: the poll times follow, everything else keeps its identity', () => {
    const first = fixtureSnapshot({ rev: 7 });
    fleetAllocationStore.apply(first);
    const held = fleetAllocationStore.snapshot!;
    const later = fixtureSnapshot({ rev: 7 });
    const at = Number(first.at ?? 0) + 60_000;
    later.at = at;
    later.machines = later.machines.map((m) => ({ ...m, polledAt: at }));
    expect(fleetAllocationStore.apply(later)).toBe(false);
    const now = fleetAllocationStore.snapshot!;
    expect(now.at).toBe(at);
    expect(now.machines.every((m) => m.polledAt === at)).toBe(true);
    expect(now.allocations).toBe(held.allocations);
    expect(now.agents).toBe(held.agents);
    // An older answer does not turn the clock back.
    fleetAllocationStore.apply(first);
    expect(fleetAllocationStore.snapshot!.at).toBe(at);
  });

  it('leaves out what has no identity and what is there twice, so a keyed list never throws', () => {
    const s = fixtureSnapshot({ rev: 8 });
    const count = s.allocations.length;
    s.allocations = [...s.allocations, s.allocations[0], null as never, {} as never, { id: 'x' } as never];
    s.machines = [...s.machines, s.machines[0], null as never];
    const machines = s.machines.length - 2;
    fleetAllocationStore.apply(s);
    expect(fleetAllocationStore.snapshot!.allocations).toHaveLength(count);
    expect(fleetAllocationStore.snapshot!.machines).toHaveLength(machines);
  });

  it('starts over for a new daemon instance, whose revisions count from the beginning', () => {
    fleetAllocationStore.apply(fixtureSnapshot({ rev: 50 }));
    expect(fleetAllocationStore.apply(fixtureSnapshot({ rev: 1, instanceId: 'inst-b' }))).toBe(true);
    expect(fleetAllocationStore.snapshot?.instanceId).toBe('inst-b');
    expect(fleetAllocationStore.apply(fixtureSnapshot({ rev: 1, instanceId: 'inst-b' }))).toBe(false);
  });

  it('accepts the reply wrapped as {snapshot}, fills missing arrays, and refuses a malformed one', async () => {
    const bare = { rev: 1, instanceId: 'i', machines: [] } as never;
    answers['fleet:allocation'] = async () => ({ ok: true, value: { snapshot: bare } });
    await fleetAllocationStore.refresh();
    expect(fleetAllocationStore.snapshot).toMatchObject({ allocations: [], agents: [], hosts: [] });
    expect(fleetAllocationStore.apply({ rev: 'x' } as never)).toBe(false);
  });

  it('keeps the last snapshot when the daemon cannot be asked, and says why only without one', async () => {
    answers['fleet:allocation'] = async () => ({ ok: false, error: { message: 'Unknown method' } });
    await fleetAllocationStore.refresh();
    expect(fleetAllocationStore.error).toBe('Unknown method');
    expect(fleetAllocationStore.available).toBe(false);

    fleetAllocationStore.apply(fixtureSnapshot());
    await fleetAllocationStore.refresh();
    expect(fleetAllocationStore.snapshot?.rev).toBe(7);
    expect(fleetAllocationStore.error).toBeNull();
  });

  // What the daemon sends (fleet-snapshot-steps): each step raises run r1's cores to its revision.
  const steps = (base: number, rev: number, instanceId = 'inst-a') => ({
    instanceId, base, rev, clock: { at: 1_900_000_000_000 + rev },
    steps: Array.from({ length: rev - base }, (_, i) => ({ rev: base + 1 + i, ops: [{ p: ['allocations', 'hub/r1', 'cores'], v: base + 1 + i }] }))
  });
  const cores = () => fleetAllocationStore.snapshot!.allocations.find((a) => a.id === 'r1')!.cores;
  const reads = () => asked.filter((a) => a.type === 'fleet:allocation');

  it('takes a pushed step onto the revision it holds, skipping the steps it has', async () => {
    answers['fleet:allocation'] = async () => ({ ok: true, value: fixtureSnapshot({ rev: 4 }) });
    const stop = fleetAllocationStore.start();
    await tick();
    handlers.get('fleet:allocationChanged')!(steps(2, 6));
    expect(fleetAllocationStore.snapshot!.rev).toBe(6);
    expect(cores()).toBe(6);
    handlers.get('fleet:allocationChanged')!(steps(2, 5)); // an older push, late
    expect(cores()).toBe(6);
    expect(reads()).toHaveLength(1);
    stop();
  });

  it('asks for what it missed when a push starts after the revision it holds, and takes no step until then', async () => {
    answers['fleet:allocation'] = async () => ({ ok: true, value: fixtureSnapshot({ rev: 4 }) });
    const stop = fleetAllocationStore.start();
    await tick();
    const before = cores();
    answers['fleet:allocation'] = async () => ({ ok: true, value: steps(4, 6) });
    handlers.get('fleet:allocationChanged')!(steps(5, 6));
    expect(cores()).toBe(before);
    expect(reads().at(-1)!.payload).toEqual({ watching: false, since: 4, instanceId: 'inst-a' });
    await tick();
    expect(fleetAllocationStore.snapshot!.rev).toBe(6);
    expect(cores()).toBe(6);
    stop();
  });

  it('asks again when the answer on its way was made before the change it heard of', async () => {
    let answer!: (v: unknown) => void;
    answers['fleet:allocation'] = () => new Promise((r) => { answer = r; });
    const stop = fleetAllocationStore.start();
    handlers.get('fleet:allocationChanged')!(steps(5, 6)); // nothing held yet, and the first answer is not here
    const first = answer;
    first({ ok: true, value: fixtureSnapshot({ rev: 4 }) });
    await tick();
    expect(fleetAllocationStore.snapshot!.rev).toBe(4);
    expect(reads()).toHaveLength(2);
    answer({ ok: true, value: steps(4, 6) });
    await tick();
    expect(fleetAllocationStore.snapshot!.rev).toBe(6);
    expect(reads()).toHaveLength(2);
    stop();
  });

  it('asks the new daemon for its snapshot when steps come from another instance', async () => {
    fleetAllocationStore.apply(fixtureSnapshot({ rev: 50 }));
    answers['fleet:allocation'] = async () => ({ ok: true, value: steps(50, 50) });
    const stop = fleetAllocationStore.start();
    await tick();
    answers['fleet:allocation'] = async () => ({ ok: true, value: fixtureSnapshot({ rev: 3, instanceId: 'inst-b' }) });
    handlers.get('fleet:allocationChanged')!(steps(2, 3, 'inst-b'));
    await tick();
    expect(fleetAllocationStore.snapshot).toMatchObject({ rev: 3, instanceId: 'inst-b' });
    stop();
  });

  it('cancels as the user on the run’s machine, and hands back the refusal', async () => {
    const run = fixtureSnapshot().allocations[0];
    answers['fleet:cancel'] = async () => ({ ok: false, error: { message: 'not-found' } });
    expect(await fleetAllocationStore.cancel(run)).toBe('not-found');
    expect(asked.find((a) => a.type === 'fleet:cancel')!.payload).toEqual({ machine: 'hub', allocationId: 'r1', force: 'user' });

    answers['fleet:cancel'] = async () => ({ ok: true, value: {} });
    expect(await fleetAllocationStore.cancel(run)).toBeNull();
    expect(asked.at(-1)!.type).toBe('fleet:allocation'); // asks again after an act
  });

  it('ends a lease through the lease table’s release, never fleet:cancel', async () => {
    const lease = fixtureSnapshot().allocations.find((a) => a.source === 'lease')!;
    answers['fleet:release'] = async () => ({ ok: true, value: { released: [] } });
    expect(await fleetAllocationStore.cancel(lease)).toBeNull();
    expect(asked.find((a) => a.type === 'fleet:release')!.payload).toEqual({ leaseId: 'l1' });
    expect(asked.some((a) => a.type === 'fleet:cancel')).toBe(false);
  });

  it('reserves with only the fields given, and unreserves by id', async () => {
    answers['fleet:reserve'] = async () => ({ ok: true, value: { allocation: { id: 'h1' } } });
    const out = await fleetAllocationStore.reserve({ machine: 'hub', queue: 'agents', kind: 'subagent', slots: 1, reason: 'review' });
    expect(out).toEqual({ allocation: { id: 'h1' }, error: null });
    expect(asked.find((a) => a.type === 'fleet:reserve')!.payload).toEqual({ machine: 'hub', queue: 'agents', kind: 'subagent', slots: 1, reason: 'review' });

    answers['fleet:reserve'] = async () => ({ ok: false, error: { message: 'over budget' } });
    expect((await fleetAllocationStore.reserve({ machine: 'hub', queue: 'agents', kind: 'other', reason: 'x' })).error).toBe('over budget');

    answers['fleet:unreserve'] = async () => ({ ok: true, value: {} });
    expect(await fleetAllocationStore.unreserve('h1')).toBeNull();
    expect(asked.find((a) => a.type === 'fleet:unreserve')!.payload).toEqual({ allocationId: 'h1' });
  });

  it('opens and closes the panel from one flag', () => {
    expect(fleetPanel.isOpen).toBe(false);
    fleetPanel.open();
    expect(fleetPanel.isOpen).toBe(true);
    fleetPanel.toggle();
    expect(fleetPanel.isOpen).toBe(false);
  });
});

describe('inventoryHosts (the inventory as hosts the rail always shows)', () => {
  it('names each machine with an ssh destination, in inventory order, by its own name; never a Windows surface', async () => {
    const { inventoryHosts } = await import('./fleet-allocation.svelte');
    const snap = fixtureSnapshot({});
    snap.machines = [
      { name: 'buildhost3', role: 'runner', state: 'ok', os: 'linux', ssh: 'buildhost3' },
      { name: 'buildhost3-win', role: 'e2e', state: 'ok', os: 'windows', ssh: 'buildhost3-win' },
      { name: 'ubuntu', role: 'wsl', state: 'ok', os: 'linux' },
      { name: 'basebox', role: 'runner', state: 'unreachable', os: 'linux', ssh: 'dev@basebox' }
    ];
    expect(inventoryHosts(snap)).toEqual([
      { uri: 'workspace://buildhost3', label: 'buildhost3' },
      { uri: 'workspace://dev@basebox', label: 'basebox' }
    ]);
    expect(inventoryHosts(null)).toEqual([]);
  });
});
