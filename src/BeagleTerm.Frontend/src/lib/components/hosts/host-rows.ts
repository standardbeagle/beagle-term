/**
 * The rows a physical machine is drawn as: one per host that runs on it (a computer and the WSL distros on
 * it, or a remote box), joined by a connector that carries the machine's name and combined cap, and under
 * each row the containers that share that host's capacity. Built from what BeagleTerm's own session servers
 * measured (`host:resources`, {@link machineViews}); anything else that knows more about a machine (shares,
 * bookings) fills the same shape. Pure: no stores, no DOM.
 */
import type { HostContainers, HostMachineWire, HostResourcesReply, HostRowWire } from '$lib/types/host-resources';

export type MeasureState = 'measured' | 'stale' | 'unknown';

/** What a row measurably uses. `unknown` has no figures, only why and, when there ever was a reading, since when. */
export interface MeasureView {
  state: MeasureState;
  cores?: number;
  memMb?: number;
  /** When the figures (or the last reading, for `unknown`) were taken, ms since the epoch. */
  at?: number;
  reason?: string;
  source?: string;
  /** Load nobody booked (services, the user's own work), when whoever measured it can tell. */
  background?: { cores: number; memMb: number };
  /** Fresh, but relayed rather than read directly (a sibling's peer-load.json). */
  secondhand?: boolean;
  /** Why it is secondhand, as the source explains it. Detail, never an error. */
  detail?: string;
}

export interface ContainerRowView {
  id: string;
  name: string;
  cpuCores?: number;
  memMb?: number;
  cpuLimitCores?: number;
  memLimitMb?: number;
  uncapped: boolean;
}

export interface ContainerGroupView {
  runtime: string;
  at: number;
  items: ContainerRowView[];
  totalCores: number;
  totalMemMb: number;
  uncappedCores: number;
  uncappedMemMb: number;
  /** Uncapped containers take a real share of the host (see {@link CONTAINER_FLAG_CPU_SHARE}); the group opens. */
  flagged: boolean;
}

export interface HostRowView {
  id: string;
  name: string;
  /** "windows", "linux · wsl", … */
  tag: string;
  state: string;
  error?: string;
  measured: MeasureView;
  /** This row's own capacity, what its containers are measured against. */
  capCores?: number;
  capMemMb?: number;
  booked?: { cores: number; memMb: number };
  /** Its configured part of the machine. */
  share?: { fraction: number; cores?: number; memMb?: number };
  /** Resources whose measured use exceeds the share. */
  over?: string[];
  containers?: ContainerGroupView;
  /** The row cannot see its sibling's bookings (and so books blind to it). */
  peerError?: string;
  /** It sees its sibling's bookings secondhand; the explanation. Not an error. */
  peerNote?: string;
}

export interface HostGroupView {
  id: string;
  name: string;
  capCores?: number;
  capMemMb?: number;
  reserve?: { cores: number; memMb: number };
  /** A row uses more than its share: the connector shows it. */
  imbalanced: boolean;
  rows: HostRowView[];
}

/** Uncapped containers using this part of their host's cores flag (and open) the container group. */
export const CONTAINER_FLAG_CPU_SHARE = 0.1;
/** …or this part of its memory. Memory is held by idle services too, so the bar is higher. */
export const CONTAINER_FLAG_MEM_SHARE = 0.25;

function num(v: number | null | undefined): number | undefined {
  return typeof v === 'number' && Number.isFinite(v) ? v : undefined;
}

/** A host's containers as a group, its totals, and whether its uncapped ones take a real share of `capCores`/`capMemMb`. */
export function containerGroup(c: HostContainers | null | undefined, capCores?: number, capMemMb?: number): ContainerGroupView | undefined {
  if (!c || c.items.length === 0) return undefined;
  const items: ContainerRowView[] = c.items.map((i) => ({
    id: i.id,
    name: i.name,
    cpuCores: num(i.cpuCores),
    memMb: num(i.memMb),
    cpuLimitCores: num(i.cpuLimitCores),
    memLimitMb: num(i.memLimitMb),
    uncapped: i.uncapped ?? num(i.cpuLimitCores) === undefined
  }));
  // Busiest first; uncapped ahead of capped at equal use, since they are what competes.
  items.sort((a, b) => (b.cpuCores ?? 0) - (a.cpuCores ?? 0) || Number(b.uncapped) - Number(a.uncapped) || a.name.localeCompare(b.name));
  const sum = (xs: ContainerRowView[], f: (x: ContainerRowView) => number | undefined) => xs.reduce((s, x) => s + (f(x) ?? 0), 0);
  const uncapped = items.filter((i) => i.uncapped);
  const uncappedCores = sum(uncapped, (i) => i.cpuCores);
  const uncappedMemMb = sum(uncapped, (i) => i.memMb);
  const flagged = (capCores !== undefined && capCores > 0 && uncappedCores >= capCores * CONTAINER_FLAG_CPU_SHARE)
    || (capMemMb !== undefined && capMemMb > 0 && uncappedMemMb >= capMemMb * CONTAINER_FLAG_MEM_SHARE);
  return {
    runtime: c.runtime,
    at: c.measuredAtMs,
    items,
    totalCores: sum(items, (i) => i.cpuCores),
    totalMemMb: sum(items, (i) => i.memMb),
    uncappedCores,
    uncappedMemMb,
    flagged
  };
}

/** One host row from BeagleTerm's own reading of it. */
export function rowView(r: HostRowWire): HostRowView {
  const reading = r.reading ?? undefined;
  const capCores = num(reading?.logicalCores);
  const capMemMb = num(reading?.memTotalMb);
  let measured: MeasureView;
  if (!reading) {
    measured = { state: 'unknown', reason: r.error ?? 'not measured' };
  } else {
    const own = num(r.ownCpuCores) !== undefined || num(r.ownMemUsedMb) !== undefined;
    const cores = own ? num(r.ownCpuCores) : num(reading.cpuCores);
    const memMb = own ? num(r.ownMemUsedMb) : num(reading.memUsedMb);
    measured = cores === undefined && memMb === undefined
      ? { state: 'unknown', at: reading.measuredAtMs, reason: 'the host could not read its own use' }
      : { state: 'measured', cores, memMb, at: reading.measuredAtMs, source: own ? 'this computer, less its WSL distros' : 'measured by BeagleTerm' };
  }
  const name = reading?.wsl ? (r.label || reading.wsl) : (reading?.hostname ?? r.label);
  return {
    id: r.key,
    name,
    tag: [reading?.os, reading?.wsl ? 'wsl' : undefined].filter(Boolean).join(' · ') || r.kind,
    state: reading ? 'ok' : 'unreachable',
    error: reading ? undefined : (r.error ?? undefined),
    measured,
    capCores,
    capMemMb,
    containers: containerGroup(reading?.containers, capCores, capMemMb)
  };
}

export function machineView(m: HostMachineWire): HostGroupView {
  return {
    id: m.name,
    name: m.name,
    capCores: num(m.capCores),
    capMemMb: num(m.capMemMb),
    imbalanced: false,
    rows: m.rows.map(rowView)
  };
}

export function machineViews(reply: HostResourcesReply | null | undefined): HostGroupView[] {
  return (reply?.machines ?? []).map(machineView);
}

// --- text ----------------------------------------------------------------------------------------

export function coresLabel(c: number | undefined): string {
  return c === undefined ? '' : String(Math.round(c * 10) / 10);
}

export function memLabel(mb: number | undefined): string {
  if (mb === undefined) return '';
  return Math.abs(mb) < 1024 ? `${Math.round(mb)} MB` : `${(mb / 1024).toFixed(1)} GB`;
}

/** "45s", "12m", "27h", "3d": how old a reading is. */
export function ageLabel(at: number | undefined, now: number): string {
  if (at === undefined) return '';
  const s = Math.max(0, Math.round((now - at) / 1000));
  if (s < 60) return `${s}s`;
  const m = Math.floor(s / 60);
  if (m < 60) return `${m}m`;
  const h = Math.floor(m / 60);
  return h < 48 ? `${h}h` : `${Math.floor(h / 24)}d`;
}

/** "3.2 cores · 6.0 GB", "unknown (last reading 27h old)", "stale 4m". Never a zero for a figure nobody read. */
export function measureText(m: MeasureView, now: number): string {
  if (m.state === 'unknown') return m.at !== undefined ? `unknown (last reading ${ageLabel(m.at, now)} old)` : 'unknown';
  const parts = [m.cores !== undefined ? `${coresLabel(m.cores)} cores` : '', m.memMb !== undefined ? memLabel(m.memMb) : ''].filter(Boolean);
  const text = parts.join(' · ') + (m.secondhand ? ' (secondhand)' : '');
  return m.state === 'stale' ? `${text} (stale, ${ageLabel(m.at, now)} old)` : text;
}

/** "the machine: 12 cores · 64.0 GB". */
export function capText(g: Pick<HostGroupView, 'capCores' | 'capMemMb'>): string {
  return [g.capCores !== undefined ? `${coresLabel(g.capCores)} cores` : '', g.capMemMb !== undefined ? memLabel(g.capMemMb) : '']
    .filter(Boolean).join(' · ');
}

/** "2 cores" / "no limit" for a container's CPU. */
export function limitText(c: ContainerRowView): string {
  if (c.uncapped) return 'no limit';
  return [c.cpuLimitCores !== undefined ? `${coresLabel(c.cpuLimitCores)} cores` : '', c.memLimitMb !== undefined ? memLabel(c.memLimitMb) : '']
    .filter(Boolean).join(' · ');
}
