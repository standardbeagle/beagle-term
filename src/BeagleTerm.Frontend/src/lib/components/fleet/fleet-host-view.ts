/**
 * The fleet's layer over the host rows (components/hosts/host-rows.ts): a physical host of the snapshot as
 * a {@link HostGroupView} — a row per tman surface, each with its share of the combined cap, what it booked
 * and what it measurably uses (the daemon's `hosts[].split`, FleetPairs.cs) — merged with what BeagleTerm's
 * own session servers measured (`host:resources`): the containers on each surface, and a measurement where
 * tman has none. A machine BeagleTerm is connected to that the inventory does not name keeps its own group.
 */
import type { FleetMachine, FleetSnapshot, FleetUsageSeries } from '$lib/types/fleet';
import { alertLevel, finishGroup, shareAlerts, sumTotal, type HostGroupView, type HostRowView, type MeasureView } from '$lib/components/hosts/host-rows';
import { groupHosts, isSilent, machineCapacity, offlineShort, surfaceBooked, type HostGroup } from '$lib/utils/fleet-view';

/** A work target's tag: its OS, and its surface when it is not the machine itself (a WSL distro, a container). */
function surfaceTag(m: FleetMachine): string {
  return [m.os, m.surface && m.surface !== 'native' ? m.surface : null].filter(Boolean).join(' · ');
}

/** A surface with no split (it stands alone): its measured use from the usage series, unless tman sees only bookings there. */
function aloneMeasure(m: FleetMachine, usage: FleetUsageSeries | undefined): MeasureView {
  const cap = machineCapacity(m);
  if (m.state !== 'ok' && m.state !== 'stale') return { state: 'unknown', reason: m.error ?? m.state, at: usage?.nowAt };
  if (!usage || usage.bookedOnly) return { state: 'unknown', reason: 'tman there measures only its bookings', at: usage?.nowAt };
  const cores = usage.cpuNow !== undefined && cap?.cores ? (usage.cpuNow / 100) * cap.cores : undefined;
  const memMb = usage.memNow !== undefined && cap?.memMb ? (usage.memNow / 100) * cap.memMb : undefined;
  if (cores === undefined && memMb === undefined) return { state: 'unknown', reason: 'no reading yet' };
  return { state: m.state === 'stale' ? 'stale' : 'measured', cores, memMb, at: usage.nowAt, source: `tman on ${m.name}` };
}

/** One host card's rows from the snapshot. */
export function fleetGroupView(group: HostGroup, snapshot: Pick<FleetSnapshot, 'hosts' | 'usage'>, now: number = Date.now()): HostGroupView {
  const split = (snapshot.hosts ?? []).find((h) => h.name === group.name)?.split;
  const usage = new Map((snapshot.usage?.machines ?? []).map((u) => [u.name, u]));
  const rows: HostRowView[] = group.surfaces.map((m) => {
    const side = split?.sides.find((s) => s.machine === m.name);
    const cap = machineCapacity(m);
    return {
      id: m.name,
      name: m.name,
      tag: surfaceTag(m),
      state: String(m.state),
      stateText: offlineShort(m, now) ?? undefined,
      silent: m.state === 'asleep' || isSilent(m),
      // Off by design is no error; its card says which mode it waits for.
      error: m.state === 'asleep' ? undefined : (m.error ?? undefined),
      measured: side ? { ...side.measured } : aloneMeasure(m, usage.get(m.name)),
      capCores: cap?.cores,
      capMemMb: cap?.memMb,
      booked: side?.booked ?? { cores: surfaceBooked(m, 'cores'), memMb: surfaceBooked(m, 'memMb') },
      share: side && group.surfaces.length > 1
        ? { fraction: side.share, cores: side.shareCap?.cores, memMb: split?.memMb !== undefined ? side.shareCap?.memMb : undefined }
        : undefined,
      over: side?.over && side.over.length > 0 ? side.over : undefined,
      // The daemon's verdicts on the machine (its free disk, FleetDisk.cs), then being over its share.
      alerts: [...(m.alerts ?? []).map((a) => ({ kind: a.kind, level: alertLevel(a.level), reason: a.reason })), ...shareAlerts(side?.over)],
      volumes: m.volumes && m.volumes.length > 0 ? m.volumes : undefined,
      peerError: side?.peerError ?? undefined,
      peerNote: side?.peerNote ?? undefined
    };
  });
  const t = split?.total;
  const total: MeasureView = t
    ? { state: (['measured', 'stale', 'partial', 'unknown'].includes(t.state) ? t.state : 'unknown') as MeasureView['state'],
        cores: t.cores, memMb: t.memMb, at: t.at, source: t.source, missing: t.missing,
        reason: t.state === 'unknown' ? t.source : undefined }
    : sumTotal(rows);
  return finishGroup({
    id: group.name,
    name: group.name,
    capCores: split?.cores ?? group.cores,
    capMemMb: split?.memMb ?? group.memMb,
    reserve: split?.userReserve ?? (group.userReserve?.cores !== undefined ? { cores: group.userReserve.cores ?? 0, memMb: group.userReserve.memMb ?? 0 } : undefined),
    total,
    imbalanced: split?.imbalanced ?? false,
    rows
  });
}

const short = (s: string) => s.toLowerCase().split('.')[0];

/** Which fleet row a row BeagleTerm measured is: this computer ↔ the surface reached locally; a distro ↔ the WSL surface; else by name. */
function matchRow(core: HostRowView, fleet: HostGroupView, machines: Map<string, FleetMachine>): HostRowView | undefined {
  if (core.id === 'local') return fleet.rows.find((r) => machines.get(r.id)?.reach === 'local');
  if (core.tag.includes('wsl')) {
    const wsl = fleet.rows.filter((r) => machines.get(r.id)?.surface === 'wsl');
    return wsl.find((r) => short(r.name) === short(core.name)) ?? (wsl.length === 1 ? wsl[0] : undefined);
  }
  return fleet.rows.find((r) => short(r.name) === short(core.name));
}

/** A total that is not the whole machine yet (partial, unknown) gives way to a complete one. */
const complete = (m: MeasureView) => m.state === 'measured' || m.state === 'stale';

/**
 * The fleet's groups with BeagleTerm's measurement layered in, and BeagleTerm's machines the fleet does not
 * name ahead of them. A core machine joins the fleet group that holds its rows (this computer's group is the
 * one with the surface this daemon reaches locally); each matched row gains its containers, and BeagleTerm's
 * figures where tman's are unknown. A core row no fleet row matches is added to the group as its own row.
 */
export function mergeHostViews(fleet: HostGroupView[], core: HostGroupView[], snapshot: Pick<FleetSnapshot, 'machines'>): HostGroupView[] {
  const machines = new Map(snapshot.machines.map((m) => [m.name, m]));
  const out = fleet.map((g) => ({ ...g, rows: g.rows.map((r) => ({ ...r, alerts: [...r.alerts] })) }));
  const alone: HostGroupView[] = [];
  for (const c of core) {
    const target = out.find((g) => c.rows.some((r) => matchRow(r, g, machines)))
      ?? out.find((g) => short(g.name) === short(c.name));
    if (!target) {
      alone.push(c);
      continue;
    }
    for (const r of c.rows) {
      const hit = matchRow(r, target, machines);
      if (!hit) {
        target.rows.push(r);
        continue;
      }
      hit.containers = r.containers;
      // BeagleTerm's own reading of the host's volumes, when it has one, is the fuller one: it replaces the fleet's
      // home-filesystem figure and that figure's disk alert, so one shortage is never shown twice.
      const ownVolumes = (r.volumes?.length ?? 0) > 0;
      if (ownVolumes) hit.volumes = r.volumes;
      hit.disks = r.disks;
      hit.pressure = r.pressure;
      hit.alerts = [...r.alerts, ...hit.alerts.filter((a) => !(ownVolumes && a.kind === 'disk'))];
      if (hit.measured.state === 'unknown' && r.measured.state !== 'unknown') hit.measured = { ...r.measured, source: 'measured by BeagleTerm' };
      hit.capCores ??= r.capCores;
      hit.capMemMb ??= r.capMemMb;
    }
    // This computer's system-wide counters are the machine, where the fleet could only sum part of it.
    if (!complete(target.total) && complete(c.total)) target.total = { ...c.total, source: `${c.total.source} (measured by BeagleTerm)` };
  }
  return [...alone, ...out.map((g) => finishGroup(g))];
}

/** Every group the panel shows: the snapshot's hosts, merged with what BeagleTerm measured. */
export function hostViews(snapshot: FleetSnapshot | null, core: HostGroupView[], now: number = Date.now()): HostGroupView[] {
  if (!snapshot) return core;
  return mergeHostViews(groupHosts(snapshot).map((g) => fleetGroupView(g, snapshot, now)), core, snapshot);
}
