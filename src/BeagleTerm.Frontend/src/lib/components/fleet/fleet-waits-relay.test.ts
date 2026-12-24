import { describe, it, expect, vi } from 'vitest';

vi.mock('$lib/stores/rpc', () => ({ tryRequest: vi.fn() }));
vi.mock('$lib/stores/fleet-allocation.svelte', () => ({ fleetAllocationStore: { live: false, snapshot: null } }));
vi.mock('$lib/stores/process-activity.svelte', () => ({ processActivity: { all: () => [], sessionManagerOf: () => undefined } }));

import { createWaitsRelay, waitsReports, REPORT_TTL_MS, RENEW_MS } from './fleet-waits-relay.svelte';
import type { FleetSnapshot, FleetAllocation } from '$lib/types/fleet';

/**
 * The window hands each terminal's daemon the runs it started (facts only; the daemon decides the why-line). One
 * report per host, an empty list for a terminal that no longer waits, nothing sent twice unless it is the lease's renewal.
 */
function snap(allocations: Partial<FleetAllocation>[], rev = 1): FleetSnapshot {
  return {
    rev, instanceId: 'i', machines: [], hosts: [], agents: [],
    allocations: allocations.map((a, i) => ({ id: `a${i}`, machine: 'build-a', kind: 'test', state: 'waiting', ...a }) as FleetAllocation)
  } as FleetSnapshot;
}

const sm = (pid: string) => ({ p1: 'sm-hub', p2: 'sm-hub', p3: 'sm-laptop' } as Record<string, string>)[pid];

describe('waitsReports', () => {
  it('groups a host\'s terminals, with place in line, why it waits and over-use', () => {
    const reports = waitsReports(snap([
      { group: 'test', state: 'waiting', position: 4, waitReason: 'memory full', origin: { method: 'label', processId: 'p1' } },
      { group: 'build', state: 'running', machine: 'build-b', owner: { host: 'x', processId: 'p1' }, overuse: { since: 1, booked: 1, measured: 4, stage: 'told' } as never },
      { group: 'test', state: 'waiting', origin: { method: 'label', processId: 'p3' } },
      // An agent's own slot is not something it waits on.
      { kind: 'agent', state: 'held', origin: { method: 'label', processId: 'p2' } },
      { group: 'test', state: 'exited', origin: { method: 'label', processId: 'p2' } }
    ]), sm, new Map());
    expect(reports).toHaveLength(2);
    const hub = reports.find((r) => r.sessionManagerId === 'sm-hub')!;
    expect(hub.ttlMs).toBe(REPORT_TTL_MS);
    expect(hub.terminals).toEqual([{ processId: 'p1', waits: [
      { noun: 'fleet run', state: 'queued', where: 'build-a', position: 4, reason: 'memory full' },
      { noun: 'fleet run', state: 'running', where: 'build-b', flag: 'using more than it booked' }
    ] }]);
  });

  it('tells a terminal that no longer waits on anything, with an empty list', () => {
    const reports = waitsReports(snap([]), sm, new Map([['sm-hub', new Set(['p1'])]]));
    expect(reports).toEqual([{ sessionManagerId: 'sm-hub', source: 'fleet', ttlMs: REPORT_TTL_MS, terminals: [{ processId: 'p1', waits: [] }] }]);
  });

  it('skips a terminal this window cannot place on a host', () => {
    expect(waitsReports(snap([{ group: 'test', origin: { method: 'label', processId: 'nobody' } }]), sm, new Map())).toEqual([]);
  });
});

describe('createWaitsRelay', () => {
  it('sends a change once, renews on its interval, and forgets everything when stopped', () => {
    vi.useFakeTimers();
    const sent: unknown[] = [];
    const relay = createWaitsRelay({ send: (r) => sent.push(r) });
    const s1 = snap([{ group: 'test', position: 2, origin: { method: 'label', processId: 'p1' } }]);
    relay.update(s1, sm);
    expect(sent).toHaveLength(1);
    relay.update(s1, sm); // nothing changed for the host
    expect(sent).toHaveLength(1);
    vi.advanceTimersByTime(RENEW_MS);
    expect(sent).toHaveLength(2); // the lease is renewed
    relay.update(snap([], 2), sm);
    expect(sent).toHaveLength(3);
    expect((sent[2] as { terminals: unknown[] }).terminals).toEqual([{ processId: 'p1', waits: [] }]);
    relay.stop();
    vi.advanceTimersByTime(RENEW_MS * 3);
    expect(sent).toHaveLength(3);
    vi.useRealTimers();
  });
});

describe('estimates in the report and the row', () => {
  it('carries the daemon\'s start and end estimates with their basis, and words them for a row', async () => {
    const { waitOf, runEstimate } = await import('./fleet-agent-waits');
    const now = Date.parse('2026-12-19T12:00:00Z');
    const queued = { id: 'q', machine: 'build-a', kind: 'test', state: 'waiting', group: 'test', position: 4, predictedWallSeconds: 660, predictedRuns: 32, estimatedStartAt: now + 15 * 60_000 } as FleetAllocation;
    expect(waitOf(queued)).toEqual({ noun: 'fleet run', state: 'queued', where: 'build-a', position: 4, startsAt: now + 15 * 60_000, basis: 'estimated from the runs ahead of it' });
    expect(runEstimate(queued, now)).toBe('starts in ~15m');
    const running = { id: 'r', machine: 'build-a', kind: 'test', state: 'running', group: 'test', predictedWallSeconds: 660, predictedRuns: 32, estimatedEndAt: now + 6 * 60_000 } as FleetAllocation;
    expect(runEstimate(running, now)).toBe('~6m left (usually up to 11m)');
    expect(waitOf(running)).toMatchObject({ state: 'running', endsAt: now + 6 * 60_000, basis: 'estimated from 32 earlier runs' });
    // Past its usual length only when it is: a run with no end to show may still be inside it.
    expect(runEstimate({ ...running, estimatedEndAt: undefined, admittedAt: now - 12 * 60_000 }, now)).toBe('past its usual 11m');
    expect(runEstimate({ ...running, estimatedEndAt: undefined, admittedAt: now - 10 * 60_000 }, now)).toBe('usually up to 11m');
    // No history: nothing is invented.
    const bare = { id: 'b', machine: 'build-a', kind: 'test', state: 'running', group: 'test' } as FleetAllocation;
    expect(runEstimate(bare, now)).toBeUndefined();
    expect(waitOf(bare)).toEqual({ noun: 'fleet run', state: 'running', where: 'build-a' });
  });
});
