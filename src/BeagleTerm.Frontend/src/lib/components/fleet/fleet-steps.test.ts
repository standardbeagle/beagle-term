import { describe, it, expect } from 'vitest';
import { isFleetSteps, takeSteps } from './fleet-steps';
import type { FleetSnapshot, FleetSteps } from '$lib/types/fleet';
import vectors from '../../../../../../tests/fixtures/fleet-steps-vectors.json';

// The page's end of the fleet's steps, over the vectors the daemon's end is held to (FleetSnapshotLogTests).
const snap = (content: unknown, rev = 1) => ({ ...(content as object), rev, at: 1, instanceId: 'i' }) as unknown as FleetSnapshot;
const push = (ops: unknown, extra: Partial<FleetSteps> = {}) =>
  ({ instanceId: 'i', base: 1, rev: 2, steps: [{ rev: 2, ops }], clock: { at: 2, polled: {} }, ...extra }) as FleetSteps;

describe('takeSteps', () => {
  it.each(vectors.cases.map((c) => [c.name, c] as const))('%s', (_, c) => {
    const held = snap(c.from);
    const before = structuredClone(held);
    expect(takeSteps(held, push(c.ops))).toEqual({ ...snap(c.to, 2), at: 2 });
    expect(held).toEqual(before); // what is drawn from is never written to
  });

  it('leaves what a step does not touch as it was, so nothing drawn from it is worked out again', () => {
    const held = snap({ machines: [{ name: 'a' }], agents: [{ id: 'x' }], allocations: [{ machine: 'a', id: 'r1' }, { machine: 'a', id: 'r2' }] });
    const next = takeSteps(held, push([{ p: ['allocations', 'a/r2', 'cores'], v: 2 }])) as FleetSnapshot;
    expect(next.agents).toBe(held.agents);
    expect(next.allocations[0]).toBe(held.allocations[0]);
    expect(next.allocations[1]).not.toBe(held.allocations[1]);
  });

  it('sets the times a revision leaves out, also when nothing else changed', () => {
    const held = snap({ machines: [{ name: 'a', polledAt: 1 }, { name: 'b' }], agents: [], allocations: [],
      usage: { start: 0, step: 1, hosts: [{ name: 'a', cpu: [], mem: [] }], machines: [] } }, 2);
    const next = takeSteps(held, push([], { base: 2, steps: [], clock: { at: 9, polled: { a: 8 }, usageHosts: { a: 7 } } })) as FleetSnapshot;
    expect(next).toMatchObject({ at: 9, rev: 2, machines: [{ polledAt: 8 }, { name: 'b' }], usage: { hosts: [{ nowAt: 7 }] } });
    expect(takeSteps(next, push([], { base: 2, steps: [], clock: { at: 5, polled: { a: 5 } } }))).toBe(next);
  });

  it('says it missed something when the steps start after the revision held, or are another daemon’s', () => {
    const held = snap({ machines: [], agents: [], allocations: [] });
    expect(takeSteps(null, push([]))).toBe('missed');
    expect(takeSteps(held, push([], { base: 2, rev: 3 }))).toBe('missed');
    expect(takeSteps(held, push([], { instanceId: 'other' }))).toBe('missed');
    expect(takeSteps(snap({ machines: [] }, 5), push([]))).toMatchObject({ rev: 5 });
  });

  it('knows steps from a whole snapshot', () => {
    expect(isFleetSteps(push([]))).toBe(true);
    expect(isFleetSteps({ rev: 2, snapshot: snap({ machines: [] }) })).toBe(false);
    expect(isFleetSteps(null)).toBe(false);
  });
});
