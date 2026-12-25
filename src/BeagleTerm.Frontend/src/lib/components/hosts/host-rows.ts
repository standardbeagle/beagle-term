/**
 * A physical machine as a tree: one row for the MACHINE — its total measured use — and, under it, its work
 * targets (the hosts work is assigned to: this computer and its WSL distros, a remote box and its distro, an
 * inventory entry that is a container), each with its use against its share and its bookings. Supporting
 * containers (a database, a tunnel — what runs on a host, not what work is sent to) are never rows: they are
 * the machine's details (`containers` on the row they run on, drawn by HostDetails only).
 *
 * Built from what BeagleTerm's own session servers measured (`host:resources`, {@link machineViews}); the fleet
 * layer fills the same shape with shares and bookings (fleet/fleet-host-view.ts). Pure: no stores, no DOM.
 */
import { count, upTo } from '$lib/utils/formats.svelte';
import type { HostContainers, HostMachineWire, HostResourcesReply, HostRowWire, HostVolume, HostDiskIo, HostPressure } from '$lib/types/host-resources';

export type MeasureState = 'measured' | 'stale' | 'partial' | 'unknown';

/**
 * What a row (or a machine) measurably uses. `unknown` has no figures, only why and, when there ever was a
 * reading, since when. `partial` is a floor — the sum of what is known — and `missing` names the rest.
 */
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
  /** For `partial`: the rows whose use is not in the figure. */
  missing?: string[];
}

/** Something wrong with a host, as its daemon judged it (HostHealth.cs) or as its share says (over it). */
export interface AlertView {
  kind: 'cpu' | 'memory' | 'io' | 'disk' | string;
  level: 'warning' | 'error';
  reason: string;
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
  /** Uncapped containers take a real share of the host (see {@link CONTAINER_FLAG_CPU_SHARE}). */
  flagged: boolean;
}

export interface HostRowView {
  id: string;
  name: string;
  /** "windows", "linux · wsl", "container", … */
  tag: string;
  state: string;
  /** While it does not answer, for how long, in words; `state` alone when nobody knows. */
  stateText?: string;
  /** It is only off or out of reach: normal, so neither its state nor its unknown use is drawn as a fault. */
  silent?: boolean;
  error?: string;
  measured: MeasureView;
  /** This row's own capacity. */
  capCores?: number;
  capMemMb?: number;
  booked?: { cores: number; memMb: number };
  /** Its configured part of the machine. */
  share?: { fraction: number; cores?: number; memMb?: number };
  /** Resources whose measured use exceeds the share. */
  over?: string[];
  /** What is wrong with it: the daemon's verdicts and being over its share. Empty when all is well. */
  alerts: AlertView[];
  /** The supporting containers running on it — the machine's DETAILS, never rows of the tree. */
  containers?: ContainerGroupView;
  /** Its volumes, disks and pressure, for the details screen. */
  volumes?: HostVolume[];
  disks?: HostDiskIo[];
  pressure?: HostPressure;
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
  /** The whole machine's measured use: system-wide, or its rows summed (partial when one is unknown). */
  total: MeasureView;
  /** A row uses more than its share. */
  imbalanced: boolean;
  /** Its work targets, the children of the machine row. */
  rows: HostRowView[];
  /** Every row's alerts, bubbled up to the machine (worst per kind), so a closed machine still shows them. */
  alerts: AlertView[];
}

/** Uncapped containers using this part of their host's cores flag the container group (details). */
export const CONTAINER_FLAG_CPU_SHARE = 0.1;
/** …or this part of its memory. Memory is held by idle services too, so the bar is higher. */
export const CONTAINER_FLAG_MEM_SHARE = 0.25;

function num(v: number | null | undefined): number | undefined {
  return typeof v === 'number' && Number.isFinite(v) ? v : undefined;
}

/** A host's supporting containers as a group, its totals, and whether its uncapped ones take a real share of the host. */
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
  items.sort((a, b) => (b.cpuCores ?? 0) - (a.cpuCores ?? 0) || Number(b.uncapped) - Number(a.uncapped) || a.name.localeCompare(b.name));
  const sum = (xs: ContainerRowView[], f: (x: ContainerRowView) => number | undefined) => xs.reduce((s, x) => s + (f(x) ?? 0), 0);
  const uncapped = items.filter((i) => i.uncapped);
  const uncappedCores = sum(uncapped, (i) => i.cpuCores);
  const uncappedMemMb = sum(uncapped, (i) => i.memMb);
  const flagged = (capCores !== undefined && capCores > 0 && uncappedCores >= capCores * CONTAINER_FLAG_CPU_SHARE)
    || (capMemMb !== undefined && capMemMb > 0 && uncappedMemMb >= capMemMb * CONTAINER_FLAG_MEM_SHARE);
  return { runtime: c.runtime, at: c.measuredAtMs, items, totalCores: sum(items, (i) => i.cpuCores), totalMemMb: sum(items, (i) => i.memMb), uncappedCores, uncappedMemMb, flagged };
}

export function alertLevel(l: string): 'warning' | 'error' {
  return l === 'error' ? 'error' : 'warning';
}

/** Being over its share is an overload of that resource, whatever the daemon says. */
export function shareAlerts(over: string[] | undefined): AlertView[] {
  return (over ?? []).map((r) => ({
    kind: r === 'mem' ? 'memory' : 'cpu',
    level: 'warning' as const,
    reason: `over its share (${r === 'mem' ? 'memory' : 'cores'})`
  }));
}

/** Alerts merged per kind: the worst level wins, the reasons are kept, each named for its row when there are several rows. */
export function bubbleAlerts(rows: Pick<HostRowView, 'name' | 'alerts'>[]): AlertView[] {
  const byKind = new Map<string, AlertView>();
  const named = rows.length > 1;
  for (const r of rows) {
    for (const a of r.alerts) {
      const reason = named ? `${r.name}: ${a.reason}` : a.reason;
      const had = byKind.get(a.kind);
      byKind.set(a.kind, had
        ? { kind: a.kind, level: had.level === 'error' || a.level === 'error' ? 'error' : 'warning', reason: `${had.reason}; ${reason}` }
        : { kind: a.kind, level: a.level, reason });
    }
  }
  const order = ['cpu', 'memory', 'io', 'disk'];
  return [...byKind.values()].sort((a, b) => (order.indexOf(a.kind) + 99) % 99 - (order.indexOf(b.kind) + 99) % 99);
}

/** The rows summed: measured when every row is, partial (a floor) when some are unknown, unknown when none is known. */
export function sumTotal(rows: Pick<HostRowView, 'name' | 'measured'>[]): MeasureView {
  if (rows.length === 1) return { ...rows[0].measured };
  const known = rows.filter((r) => r.measured.state !== 'unknown');
  const missing = rows.filter((r) => r.measured.state === 'unknown').map((r) => r.name);
  if (known.length === 0) return { state: 'unknown', reason: 'none of its hosts could be measured', missing };
  const cores = known.every((r) => r.measured.cores !== undefined) ? known.reduce((s, r) => s + r.measured.cores!, 0) : undefined;
  const memMb = known.every((r) => r.measured.memMb !== undefined) ? known.reduce((s, r) => s + r.measured.memMb!, 0) : undefined;
  const at = Math.min(...known.map((r) => r.measured.at ?? Infinity));
  return {
    state: missing.length > 0 ? 'partial' : known.some((r) => r.measured.state === 'stale') ? 'stale' : 'measured',
    cores, memMb, at: Number.isFinite(at) ? at : undefined,
    source: `the sum of ${known.map((r) => r.name).join(', ')}`,
    missing: missing.length > 0 ? missing : undefined
  };
}

/** Rows' alerts bubbled up, ready to draw. */
export function finishGroup(g: Omit<HostGroupView, 'alerts'>): HostGroupView {
  return { ...g, alerts: bubbleAlerts(g.rows) };
}

/** Something on the machine wants a look: a row over its share, use unknown or partial, or any alert. */
export function groupAttention(g: HostGroupView): boolean {
  if (g.imbalanced || g.alerts.length > 0 || g.rows.some((r) => !r.silent && r.measured.state === 'unknown')) return true;
  // A silent row leaves the machine's total unknown or partial, and that is all there is to say about it.
  return (g.total.state === 'unknown' || g.total.state === 'partial') && !g.rows.some((r) => r.silent && r.measured.state === 'unknown');
}

/**
 * Whether a machine's children are shown: the user's remembered choice, else the place's default — the dock is
 * mini (closed), the panel shows its children (open). Attention never forces the dock open: it flags the closed
 * line instead, and the panel is open already.
 */
export function treeOpen(place: 'dock' | 'panel', choice: boolean | undefined): boolean {
  return choice ?? place === 'panel';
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
    alerts: (reading?.alerts ?? []).map((a) => ({ kind: a.kind, level: alertLevel(a.level), reason: a.reason })),
    containers: containerGroup(reading?.containers, capCores, capMemMb),
    volumes: reading?.volumes ?? undefined,
    disks: reading?.disks ?? undefined,
    pressure: reading?.pressure ?? undefined
  };
}

/**
 * A machine's total from BeagleTerm's readings: this computer's own system-wide counters (on Windows they hold the
 * WSL VM), else a Windows row beside its distros (same reason), else the rows summed.
 */
function machineTotal(m: HostMachineWire, rows: HostRowView[]): MeasureView {
  const wide = m.rows.find((r) => r.reading && (r.kind === 'local' || (r.reading.os === 'windows' && m.rows.length > 1)));
  const reading = wide?.reading;
  if (reading && (num(reading.cpuCores) !== undefined || num(reading.memUsedMb) !== undefined))
    return { state: 'measured', cores: num(reading.cpuCores), memMb: num(reading.memUsedMb), at: reading.measuredAtMs,
      source: `${reading.hostname}'s system-wide counters` };
  return sumTotal(rows);
}

export function machineView(m: HostMachineWire): HostGroupView {
  const rows = m.rows.map(rowView);
  return finishGroup({ id: m.name, name: m.name, capCores: num(m.capCores), capMemMb: num(m.capMemMb), total: machineTotal(m, rows), imbalanced: false, rows });
}

export function machineViews(reply: HostResourcesReply | null | undefined): HostGroupView[] {
  return (reply?.machines ?? []).map(machineView);
}

// --- indicators ----------------------------------------------------------------------------------

/** One status icon on a line: load (CPU or memory), IO, or drive space. */
export interface IndicatorView {
  kind: 'load' | 'io' | 'disk';
  level: 'warning' | 'error';
  glyph: string;
  label: string;
}

const GLYPH = { load: '▲', io: '⇅', disk: '◧' } as const;
const WORD = { load: 'Overloaded', io: 'IO saturated', disk: 'Low drive space' } as const;

/** The icons a line shows: none when all is well. CPU and memory share the load icon. */
export function indicators(alerts: AlertView[]): IndicatorView[] {
  const out: IndicatorView[] = [];
  const add = (kind: IndicatorView['kind'], of: AlertView[]) => {
    if (of.length === 0) return;
    out.push({ kind, level: of.some((a) => a.level === 'error') ? 'error' : 'warning', glyph: GLYPH[kind], label: `${WORD[kind]}: ${of.map((a) => a.reason).join('; ')}` });
  };
  add('load', alerts.filter((a) => a.kind === 'cpu' || a.kind === 'memory'));
  add('io', alerts.filter((a) => a.kind === 'io'));
  add('disk', alerts.filter((a) => a.kind === 'disk'));
  return out;
}

// --- text ----------------------------------------------------------------------------------------

/**
 * A row's free disk, for its line: the volume that most needs a look (an `error` level first, then a `warning`, then
 * the least free) as "◧ / 2.1 GB free", with its level. Undefined when the row has no volume reading — unknown is
 * drawn as nothing, never as fine.
 */
export function diskFreeView(volumes: HostVolume[] | undefined): { text: string; level: 'ok' | 'warning' | 'error'; title: string } | undefined {
  if (!volumes || volumes.length === 0) return undefined;
  const rank = (l: string) => (l === 'error' ? 0 : l === 'warning' ? 1 : 2);
  const v = [...volumes].sort((a, b) => rank(a.level) - rank(b.level) || a.freeMb - b.freeMb)[0];
  const level = v.level === 'error' || v.level === 'warning' ? v.level : 'ok';
  const pct = v.totalMb > 0 ? Math.round((1000 * v.freeMb) / v.totalMb) / 10 : 0;
  return {
    text: `${v.mount} ${memLabel(v.freeMb)} free`,
    level,
    title: `${v.mount}: ${memLabel(v.freeMb)} free of ${memLabel(v.totalMb)} (${pct}%)${level === 'ok' ? '' : level === 'error' ? ', nearly full' : ', low'}`
  };
}

export function coresLabel(c: number | undefined): string {
  return c === undefined ? '' : upTo(c, 1);
}

export function memLabel(mb: number | undefined): string {
  if (mb === undefined) return '';
  return Math.abs(mb) < 1024 ? `${Math.round(mb)} MB` : `${count(mb / 1024, 1)} GB`;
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

/** "3.2 cores · 6.0 GB", "≥ 5 cores · … (partial: box-win unknown)", "unknown (last reading 27h old)". Never a zero for a figure nobody read. */
export function measureText(m: MeasureView, now: number): string {
  if (m.state === 'unknown') return m.at !== undefined ? `unknown (last reading ${ageLabel(m.at, now)} old)` : 'unknown';
  const parts = [m.cores !== undefined ? `${coresLabel(m.cores)} cores` : '', m.memMb !== undefined ? memLabel(m.memMb) : ''].filter(Boolean);
  if (m.state === 'partial') return `≥ ${parts.join(' · ')} (partial: ${(m.missing ?? []).join(', ') || 'some hosts'} unknown)`;
  const text = parts.join(' · ') + (m.secondhand ? ' (secondhand)' : '');
  return m.state === 'stale' ? `${text} (stale, ${ageLabel(m.at, now)} old)` : text;
}

/** "12 cores · 64.0 GB". */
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

/** "4.2 of 5 cores" — a row's use against its share, or its own capacity when it has no share. */
export function useOfShareText(r: HostRowView): string {
  const m = r.measured;
  if (m.state === 'unknown') return '';
  const shareCores = r.share?.cores;
  const parts: string[] = [];
  if (m.cores !== undefined) parts.push(shareCores !== undefined ? `${coresLabel(m.cores)} of ${coresLabel(shareCores)} cores` : `${coresLabel(m.cores)} cores`);
  if (m.memMb !== undefined) parts.push(r.share?.memMb !== undefined ? `${memLabel(m.memMb)} of ${memLabel(r.share.memMb)}` : memLabel(m.memMb));
  return parts.join(' · ');
}
