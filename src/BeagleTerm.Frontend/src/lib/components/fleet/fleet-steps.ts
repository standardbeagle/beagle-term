/**
 * The fleet snapshot's steps, as the daemon makes them (FleetSnapshotLog): what changed from one revision to the next, so a page
 * is sent one value in a hundred and not the whole snapshot. A step holds only onto the revision it was made from; `takeSteps`
 * says when the page has missed one, and the store asks then. Model: tests/Statewalk/models/checked/fleet-snapshot-steps.kdl; both ends are held to
 * tests/fixtures/fleet-steps-vectors.json.
 */
import type { FleetSnapshot, FleetStepOp, FleetSteps } from '$lib/types/fleet';
import { toMs } from '$lib/utils/fleet-view';

type Entry = Record<string, unknown>;
const byName = (e: Entry) => e?.name as string;

/** The lists whose entries a path names by key; every other list is one value. The daemon's `KeyOf`. */
const KEYS: Record<string, (e: Entry) => string> = {
  hosts: byName,
  machines: byName,
  'usage.hosts': byName,
  'usage.machines': byName,
  agents: (e) => e?.id as string,
  allocations: (e) => `${e?.machine}/${e?.id}`
};

function change(node: unknown, op: FleetStepOp, at: number): unknown {
  const key = Array.isArray(node) ? KEYS[op.p.slice(0, at).join('.')] : undefined;
  if (at === op.p.length) {
    if (!op.order) return op.v;
    const held = new Map((node as Entry[]).map((e) => [key!(e), e]));
    return op.order.filter((k) => held.has(k)).map((k) => held.get(k));
  }
  const name = op.p[at];
  const gone = op.drop && at === op.p.length - 1;
  if (key) {
    const list = node as Entry[];
    const i = list.findIndex((e) => key(e) === name);
    if (gone) return list.filter((_, j) => j !== i);
    if (i < 0) return [...list, change(undefined, op, at + 1)];
    const copy = [...list];
    copy[i] = change(list[i], op, at + 1) as Entry;
    return copy;
  }
  const copy: Entry = { ...(node as Entry | undefined) };
  if (gone) delete copy[name];
  else copy[name] = change(copy[name], op, at + 1);
  return copy;
}

/** The entries with the times `clock` gives them; the list itself when it gives none. */
function timed<T extends { name: string }>(list: T[], field: string, clock: Record<string, number> | undefined): T[] {
  return clock ? list.map((e) => (clock[e.name] === undefined ? e : { ...e, [field]: clock[e.name] })) : list;
}

export function isFleetSteps(v: unknown): v is FleetSteps {
  const s = v as FleetSteps | null;
  return !!s && typeof s === 'object' && typeof s.instanceId === 'string' && typeof s.base === 'number' && typeof s.rev === 'number'
    && Array.isArray(s.steps);
}

/**
 * `held` brought to the steps' revision: what did not change keeps its identity. `held` itself when the steps hold nothing newer,
 * and `'missed'` when they start after the revision held (or are another daemon's): they cannot be taken, and the page must ask.
 */
export function takeSteps(held: FleetSnapshot | null, s: FleetSteps): FleetSnapshot | 'missed' {
  if (!held || held.instanceId !== s.instanceId || held.rev < s.base) return 'missed';
  if (held.rev > s.rev) return held;
  let next: unknown = held;
  for (const step of s.steps) {
    if (step.rev <= held.rev) continue;
    for (const op of step.ops) next = change(next, op, 0);
  }
  const taken = next as FleetSnapshot;
  if (held.rev === s.rev && (toMs(s.clock?.at) ?? 0) <= (toMs(held.at) ?? 0)) return held;
  const { at, polled, usageHosts, usageMachines } = s.clock ?? {};
  return {
    ...taken,
    rev: s.rev,
    at: at ?? taken.at,
    machines: timed(taken.machines, 'polledAt', polled),
    usage: taken.usage && {
      ...taken.usage,
      hosts: timed(taken.usage.hosts, 'nowAt', usageHosts),
      machines: timed(taken.usage.machines, 'nowAt', usageMachines)
    }
  };
}
