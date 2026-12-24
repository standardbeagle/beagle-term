import { describe, it, expect } from 'vitest';
import {
  agentTree, ageText, allocationActions, barBooked, allocationChips, allocationOrigin, barDescription, bytesText, cancelQuestion, filterAllocations, fleetSummary, machineRunCounts,
  causesText, faultsText, groupHosts, hostBar, memText, ratioText, overuseText, overuseTitle, shareText, sortAllocations, surfaceBooked, statsChart, toMs, waitText
} from './fleet-view';
import { fixtureSnapshot, NOW } from '$lib/components/fleet/fleet-fixtures';
import type { FleetAllocation, FleetMachine, FleetRunDay } from '$lib/types/fleet';

const seg = (bar: ReturnType<typeof hostBar>) => bar!.segments.map((s) => [s.kind, s.label, s.value]);

describe('work a queue books for the machine\'s other surface', () => {
  const machines = [
    { name: 'box', role: 'runner', state: 'ok', host: 'box', os: 'linux', queues: [{ name: 'default', budget: { cores: 6, memMb: 14_396 }, booked: { cores: 12, memMb: 16_896 }, forPeer: { cores: 6, memMb: 13_056 } }] },
    { name: 'box-win', role: 'e2e', state: 'ok', host: 'box', os: 'windows', fromPeer: { cores: 6, memMb: 13_056 }, queues: [{ name: 'default', budget: { cores: 0, memMb: 4395 }, booked: { cores: 0, memMb: 0 } }] }
  ] as FleetMachine[];

  it('counts it on the surface that does the work', () => {
    expect(machines.map((m) => [surfaceBooked(m, 'cores'), surfaceBooked(m, 'memMb')])).toEqual([[6, 3840], [6, 13_056]]);
    const bar = hostBar(groupHosts({ machines, hosts: [{ name: 'box', cores: 8, memMb: 32_768, surfaces: ['box', 'box-win'] }] })[0], 'cores')!;
    expect(bar.segments.filter((x) => x.kind === 'surface').map((x) => [x.label, x.value])).toEqual([['box', 6], ['box-win', 6]]);
  });
});

describe('groupHosts', () => {
  it('draws one card per physical host with its surfaces in the host order, and lets a machine with no host stand alone', () => {
    const groups = groupHosts(fixtureSnapshot());
    expect(groups.map((g) => [g.name, g.surfaces.map((m) => m.name), g.standalone])).toEqual([
      ['hub', ['hub'], false],
      ['basebox', ['basebox', 'basebox-win'], false],
      ['buildhost3', ['buildhost3'], true],
      ['basebox2-win', ['basebox2-win'], true],
      ['mac', ['mac'], true]
    ]);
    expect(groups.find((g) => g.name === 'mac')!.cores).toBe(10);
  });

  it('groups by Machine.host when the host lists no surfaces, and accepts the old host-capacity object', () => {
    const s = fixtureSnapshot({
      hosts: [{ name: 'desk', cores: 12, memMb: 1000, surfaces: [] }],
      machines: [
        { name: 'win', role: 'local', state: 'ok', host: 'desk' },
        { name: 'wsl', role: 'wsl', state: 'ok', host: 'desk' },
        { name: 'old', role: 'runner', state: 'ok', host: { cores: 4, memMb: 2048 } }
      ]
    });
    const groups = groupHosts(s);
    expect(groups.map((g) => [g.name, g.surfaces.map((m) => m.name)])).toEqual([['desk', ['win', 'wsl']], ['old', ['old']]]);
    expect(groups[1].cores).toBe(4);
  });
});

describe('hostBar', () => {
  const groups = groupHosts(fixtureSnapshot());
  const ab = groups.find((g) => g.name === 'basebox')!;
  const hub = groups.find((g) => g.name === 'hub')!;

  it('splits a shared host into a segment per surface, the reserve the user load is using, load beyond it, and free', () => {
    const bar = hostBar(ab, 'cores')!;
    expect(seg(bar)).toEqual([
      ['surface', 'basebox', 3], ['surface', 'basebox-win', 4],
      ['reserve-used', 'your load (reserve)', 2], ['unattributed', 'unattributed', 1], ['free', 'free', 6]
    ]);
    expect(bar.total).toBe(16);
    expect(bar.over).toBe(false);
    expect(bar.segments.reduce((a, s) => a + s.percent, 0)).toBeCloseTo(100);
    expect(bar.segments[1].percent).toBeCloseTo(25);
  });

  it('counts machine-wide unattributed load once per surface, not once per queue, and shows the idle reserve hatched', () => {
    expect(seg(hostBar(hub, 'cores'))).toEqual([
      ['surface', 'hub', 4], ['reserve-used', 'your load (reserve)', 1], ['reserve', 'user reserve', 1], ['free', 'free', 2]
    ]);
    expect(seg(hostBar(hub, 'memMb'))).toEqual([
      ['surface', 'hub', 6144], ['reserve-used', 'your load (reserve)', 2048], ['reserve', 'user reserve', 4096], ['free', 'free', 4096]
    ]);
  });

  it('draws slots against the slot budget with no reserve, and nothing when no slots are budgeted', () => {
    expect(seg(hostBar(hub, 'slots'))).toEqual([['surface', 'hub', 3], ['free', 'free', 1]]);
    expect(hostBar(ab, 'slots')).toBeNull();
  });

  it('marks a host whose bookings exceed its capacity, scaling the bar to what is used', () => {
    const over = { ...hub, cores: 4 };
    const bar = hostBar(over, 'cores')!;
    expect(bar.over).toBe(true);
    expect(bar.segments.some((s) => s.kind === 'free')).toBe(false);
    expect(bar.segments.reduce((a, s) => a + s.percent, 0)).toBeCloseTo(100);
    expect(barDescription(bar)).toContain('over capacity');
  });

  it('does not call a machine overbooked for load nobody booked', () => {
    // 4 booked and 1 kept of 8, beside 6 cores of load no run booked: busy, but its bookings fit.
    const q = { ...hub.surfaces[0].queues![0], unattributed: { cores: 7, memMb: 0 } };
    const bar = hostBar({ ...hub, surfaces: [{ ...hub.surfaces[0], queues: [q] }] }, 'cores')!;
    expect([barBooked(bar), bar.over]).toEqual([4, false]);
    expect(barDescription(bar)).not.toContain('over capacity');
  });

  it('falls back to the budgets when the capacity is unknown, and says so', () => {
    const g = { name: 'x', surfaces: [fixtureSnapshot().machines[2]], standalone: true };
    const bar = hostBar(g, 'cores')!;
    expect(bar.capacityKnown).toBe(false);
    expect(bar.total).toBe(4 + 3 + 2); // booked + unattributed + what the queue still has free
    expect(barDescription(bar)).toMatch(/^Cores 9 budgeted:/);
    expect(hostBar({ name: 'b', surfaces: [fixtureSnapshot().machines[3]], standalone: true }, 'cores')).toBeNull();
  });
});

describe('overuse handled without asking', () => {
  const a = (overuse: FleetAllocation['overuse']) =>
    ({ id: 'x', machine: 'm', kind: 'other', state: 'running', labels: {}, overuse }) as FleetAllocation;

  it('says a booking BeagleTerm raised on its own was raised automatically, and a watched run is left running', () => {
    expect(overuseText(a({ since: 0, booked: 4, measured: 9, stage: 'raised', auto: true }))).toBe('9/4c · booking raised automatically');
    expect(overuseText(a({ since: 0, booked: 4, measured: 9, stage: 'raised' }))).toBe('9/4c · booking raised');
    expect(overuseText(a({ since: 0, booked: 4, measured: 9, stage: 'watching', auto: true }))).toBe('9/4c · harms nothing, nobody messaged');
    expect(overuseTitle(a({ since: 0, booked: 4, measured: 9, stage: 'watching', auto: true }))).toContain('nobody was messaged: it harms nothing');
    expect(overuseTitle(a({ since: 0, booked: 4, measured: 9, stage: 'told', need: 'waiting' }))).toContain('other work waits because of it');
  });
});

describe('allocationOrigin', () => {
  const a = (origin?: FleetAllocation['origin'], labels: Record<string, string> = {}) =>
    ({ id: 'x', machine: 'm', kind: 'other', state: 'running', origin, labels }) as FleetAllocation;

  it('names project, agent and pane when the daemon knows them', () => {
    expect(allocationOrigin(a({ method: 'ssh-socket', project: 'story', agent: 'claude', pane: '%6', processId: 'p' }))).toBe(
      'started by story · claude %6'
    );
    expect(allocationOrigin(a({ method: 'label', agent: 'codex', processId: 'p' }))).toBe('started by codex');
  });

  it('falls back to the terminal, then says unknown, and says nothing before it has looked', () => {
    expect(allocationOrigin(a({ method: 'ancestry', name: 'bash', host: 'buildhost3', processId: 'p' }))).toBe('started by bash on buildhost3');
    expect(allocationOrigin(a({ method: 'label', processId: '0123456789abcdef' }))).toBe('started by 01234567');
    expect(allocationOrigin(a({ method: 'unknown' }))).toBe('origin unknown');
    expect(allocationOrigin(a(undefined))).toBe('');
  });

  it('does not repeat the origin label as a chip', () => {
    expect(allocationChips(a(undefined, { origin: 'hub/p', repo: 'x' }))).toEqual([['repo', 'x']]);
  });
});

describe('allocations', () => {
  const rows = fixtureSnapshot().allocations;

  it('filters by kind, machine, agent, state and text', () => {
    expect(filterAllocations(rows, { machine: 'hub' }).map((a) => a.id)).toEqual(['r1', 'r2', 'a1', 'r4']);
    expect(filterAllocations(rows, { agent: 'daemon', state: 'running' }).map((a) => a.id)).toEqual(['r3']);
    expect(filterAllocations(rows, { kind: 'e2e' }).map((a) => a.id)).toEqual(['r3', 'l1']);
    expect(filterAllocations(rows, { text: 'BEAGLE-TERM' }).map((a) => a.id)).toEqual(['r1']);
  });

  it('puts waiting first by default and sorts by a column either way', () => {
    expect(sortAllocations(rows, null, 'asc', NOW).map((a) => a.id)).toEqual(['r2', 'a1', 'r1', 'r3', 'l1', 'r4']);
    expect(sortAllocations(rows, 'cores', 'desc', NOW).slice(0, 2).map((a) => a.id)).toEqual(['r1', 'r2']);
    expect(sortAllocations(rows, 'age', 'desc', NOW)[0].id).toBe('a1');
    expect(sortAllocations(rows, 'title', 'asc', NOW)[0].id).toBe('l1');
  });

  it('offers what the daemon says, and only Cancel on a live run when it says nothing', () => {
    const by = (id: string) => rows.find((a) => a.id === id)!;
    expect(allocationActions(by('a1'))).toEqual(['cancel', 'unreserve']);
    expect(allocationActions(by('r1'))).toEqual(['cancel']);
    expect(allocationActions(by('r4'))).toEqual([]);
    expect(allocationActions({ ...by('r1'), actions: [] })).toEqual([]);
  });

  it('names the run, its agent and its machine in the cancel question', () => {
    const q = cancelQuestion(rows[0]);
    expect(q).toContain('"gate"');
    expect(q).toContain('agent fleet-panel');
    expect(q).toContain('on hub');
    expect(cancelQuestion(rows[1] as FleetAllocation)).toContain('place in the queue');
  });
});

describe('agentTree', () => {
  it('nests subagents under their agent with their bookings, from childIds or parentId', () => {
    const roots = agentTree(fixtureSnapshot());
    expect(roots.map((n) => n.agent.id)).toEqual(['g1', 'g3']);
    expect(roots[0].children.map((n) => n.agent.id)).toEqual(['g2']);
    expect(roots[0].allocations.map((a) => a.id)).toEqual(['r1', 'a1']);
    const viaParent = agentTree({
      agents: [{ id: 'p', host: 'local', name: 'p' }, { id: 'c', host: 'local', name: 'c', parentId: 'p' }],
      allocations: []
    });
    expect(viaParent[0].children[0].agent.id).toBe('c');
  });

  it('survives a cycle: every agent still gets exactly one row', () => {
    const roots = agentTree({
      agents: [{ id: 'a', host: 'h', name: 'a', childIds: ['b'] }, { id: 'b', host: 'h', name: 'b', childIds: ['a'] }],
      allocations: []
    });
    const ids: string[] = [];
    const walk = (ns: typeof roots) => ns.forEach((n) => { ids.push(n.agent.id); walk(n.children); });
    walk(roots);
    expect(ids.sort()).toEqual(['a', 'b']);
  });
});

describe('summary and units', () => {
  it('says slots for a machine with an agent budget, live runs, unreadable machines and the queue', () => {
    const grouped = fixtureSnapshot({ allocations: fixtureSnapshot().allocations.map((a) => (/^r[123]$/.test(a.id) ? { ...a, group: 'test' as const } : a)) });
    expect(fleetSummary(grouped)).toBe('hub 3/4 agents · basebox 1 running · basebox-win leased · buildhost3 unreachable · mac stale · 1 waiting');
    expect(fleetSummary(fixtureSnapshot({ machines: [{ name: 'x', role: 'runner', state: 'ok' }], allocations: [] }))).toBe('all idle');
    expect(fleetSummary(null)).toBeNull();
    // What the daemon put in no group is no run: a container's standing hold, a run inside another.
    const unleased = fixtureSnapshot().allocations.filter((a) => a.source !== 'lease');
    const s = fixtureSnapshot({ machines: [{ name: 'x', role: 'runner', state: 'ok' }], allocations: unleased.map((a) => ({ ...a, machine: 'x' })) });
    expect([fleetSummary(s), machineRunCounts(s, 'x')]).toEqual(['all idle', { running: 0, waiting: 0 }]);
  });

  it('formats times and sizes', () => {
    expect(toMs('2027-01-01T00:00:00Z')).toBe(Date.parse('2027-01-01T00:00:00Z'));
    expect(toMs('garbage')).toBeUndefined();
    expect(ageText(NOW - 65 * 60_000, NOW)).toBe('1h 5m');
    expect(ageText(NOW - 50 * 3_600_000, NOW)).toBe('2d 2h');
    expect(ageText(undefined, NOW)).toBe('');
    expect(memText(512)).toBe('512 MB');
    expect(memText(6144)).toBe('6.0 GB');
    expect(bytesText(1_500_000_000)).toBe('1.4 GB');
  });
});

describe('the efficiency view', () => {
  const day = (date: string, runs: number, waitP90Seconds?: number): FleetRunDay => ({
    date, runs, kinds: {}, failures: 0, cpuHours: 0, wallHours: 0, bookedCoreHours: 0, waited: runs, waitP90Seconds
  });

  it('says waits and shares in words', () => {
    expect([waitText(0), waitText(42.4), waitText(300), waitText(4080), waitText(undefined), waitText(null)])
      .toEqual(['0s', '42s', '5m', '1h 8m', '–', '–']);
    expect([shareText(0.234), shareText(0), shareText(undefined)]).toEqual(['23%', '0%', '–']);
  });

  it("says the fleet's faults apart from what it cannot split, and never re-labels a verdict", () => {
    // classified: only the daemon's fleet faults
    expect(faultsText({ failures: 3, fleetFaults: 3, unclassifiedFailures: 0 })).toBe('3');
    // hours from before outcomes: their failures (tests among them) are shown apart, unsplit
    expect(faultsText({ failures: 7, fleetFaults: 2, unclassifiedFailures: 5 })).toBe('2+5?');
    // an older daemon sends no split at all: every failure is unsplit, none is called a fleet fault
    expect(faultsText({ failures: 4 })).toBe('0+4?');
    expect(faultsText({ failures: 0 })).toBe('0');
    expect(causesText({ lost: 1, 'queue-timeout': 3, tempfail: 3 })).toBe('queue-timeout 3, tempfail 3, lost 1');
    expect(causesText(undefined)).toBe('');
    expect([ratioText(2.04), ratioText(1), ratioText(undefined)]).toEqual(['2x', '1x', '–']);
  });

  it('draws a bar per day scaled to the busiest, and the p90 wait as a line broken where a day had none', () => {
    const c = statsChart([day('d1', 10, 60), day('d2', 20, 120), day('d3', 0), day('d4', 5, 30)], 104, 54, 2);
    expect(c.maxRuns).toBe(20);
    expect(c.maxWait).toBe(120);
    expect(c.bars.map((b) => [b.date, b.height, b.y])).toEqual([['d1', 25, 27], ['d2', 50, 2], ['d3', 0, 52], ['d4', 12.5, 39.5]]);
    expect(c.bars.every((b) => b.width === 17.5)).toBe(true);
    expect(c.waitPath).toBe('M14.5 27L39.5 2M89.5 39.5');
    expect(statsChart([], 100, 50)).toEqual({ bars: [], waitPath: '', maxRuns: 1, maxWait: 1 });
  });
});
