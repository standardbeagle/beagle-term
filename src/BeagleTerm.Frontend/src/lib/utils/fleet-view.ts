/**
 * Pure shaping of a {@link FleetSnapshot} for the Fleet panel and the dock's one-line summary.
 *
 * Nothing here decides policy. Budgets, reserves, who may cancel what: the daemon (and tman) say,
 * and these functions only arrange what they said for drawing — grouping surfaces under their
 * physical host, splitting a bar into the segments the snapshot already accounts for, filtering
 * and sorting rows the user asked to see.
 */
import { count, dayTime, compareNames, upTo } from '$lib/utils/formats.svelte';
import type {
  FleetAgent, FleetAllocation, FleetAction, FleetAwayRun, FleetBusy, FleetCapacity, FleetHost, FleetMachine, FleetQueue,
  FleetRunDay, FleetSnapshot, FleetTime
} from '$lib/types/fleet';

/**
 * The command that clears a runner's idle worktrees (older than 24h by default): the panel shows it
 * to copy, never runs it — pruning stays fleet-run's.
 */
export function pruneCommand(machine: string): string {
  return `fleet-run prune --host ${machine}`;
}

// --- Time and units ------------------------------------------------------------------------------

/** Epoch ms from a number or an ISO string; undefined when absent or unreadable. */
export function toMs(t: FleetTime | null | undefined): number | undefined {
  if (t === null || t === undefined || t === '') return undefined;
  if (typeof t === 'number') return Number.isFinite(t) ? t : undefined;
  const ms = Date.parse(t);
  return Number.isFinite(ms) ? ms : undefined;
}

/** "30s", "4m", "1h 5m", "2d 3h"; "" when the time is unknown. */
export function ageText(since: FleetTime | null | undefined, now: number): string {
  const ms = toMs(since);
  if (ms === undefined) return '';
  const s = Math.max(0, Math.round((now - ms) / 1000));
  if (s < 60) return `${s}s`;
  const m = Math.floor(s / 60);
  if (m < 60) return `${m}m`;
  const h = Math.floor(m / 60);
  if (h < 48) return `${h}h ${m % 60}m`;
  return `${Math.floor(h / 24)}d ${h % 24}h`;
}

/** "21:52", or "Dec 18, 21:52" on another day. */
export function clockText(at: number, now: number): string {
  return dayTime(at, now);
}

type Contact = Pick<FleetMachine, 'state' | 'downSince' | 'answeredAt' | 'polledAt'>;

/**
 * Whether a machine is merely silent: it was asked and does not answer. That is normal (switched off, out of reach) and never drawn as a
 * fault. One the daemon has no way to ask reads `unreachable` too, but without a `downSince`: that one is a fault of the setup.
 */
export function isSilent(m: Pick<FleetMachine, 'state' | 'downSince'>): boolean {
  return (m.state === 'unreachable' || m.state === 'stale') && toMs(m.downSince) !== undefined;
}

/** "offline 1h 2m": how long a machine has not answered, where there is room for little. Null while it answers, or when the daemon does not say. */
export function offlineShort(m: Pick<FleetMachine, 'state' | 'downSince'>, now: number): string | null {
  return m.state === 'unreachable' && toMs(m.downSince) !== undefined ? `offline ${ageText(m.downSince, now)}` : null;
}

/**
 * A machine that does not answer, in words: "offline since 21:52 (1h 2m)"; "not answering, shown as of 40s ago" while its last
 * report is still on show. Null while it answers, or when the daemon does not say since when (an older one).
 */
export function offlineText(m: Contact, now: number): string | null {
  const since = toMs(m.downSince);
  if (since === undefined) return null;
  if (m.state === 'stale') return `not answering, shown as of ${ageText(m.answeredAt ?? m.polledAt, now)} ago`;
  if (m.state !== 'unreachable') return null;
  return toMs(m.answeredAt) === undefined ? `offline, no answer yet in ${ageText(since, now)}` : `offline since ${clockText(since, now)} (${ageText(since, now)})`;
}

/** What a run of a machine that does not answer was doing: "waiting for buildhost3, last seen 7:12 AM". */
export function awayText(machine: string, run: Pick<FleetAwayRun, 'state'>, lastSeenAt: FleetTime, now: number): string {
  const seen = toMs(lastSeenAt);
  return `${run.state === 'waiting' ? 'waiting for' : 'was running on'} ${machine}${seen === undefined ? '' : `, last seen ${clockText(seen, now)}`}`;
}

/** "512 MB", "6.0 GB". */
export function memText(mb: number | undefined | null): string {
  if (mb === undefined || mb === null || !Number.isFinite(mb)) return '';
  if (Math.abs(mb) < 1024) return `${Math.round(mb)} MB`;
  return `${count(mb / 1024, 1)} GB`;
}

/** "1.2 GB", "340 MB", "12 KB". */
export function bytesText(bytes: number | undefined | null): string {
  if (bytes === undefined || bytes === null || !Number.isFinite(bytes)) return '';
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let v = bytes;
  let i = 0;
  while (Math.abs(v) >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  return i === 0 ? `${v} B` : `${count(v, v >= 100 ? 0 : 1)} ${units[i]}`;
}

/** Cores with at most one decimal: 3, 0.5, 2.3. */
export function coresText(c: number | undefined | null): string {
  if (c === undefined || c === null || !Number.isFinite(c)) return '';
  return upTo(c, 1);
}

// --- Hosts ---------------------------------------------------------------------------------------

/** The physical host a machine names, or undefined (the first contract draft's capacity object). */
export function machineHostName(m: FleetMachine): string | undefined {
  return typeof m.host === 'string' && m.host ? m.host : undefined;
}

/** A machine's own capacity, from `capacity` or the earlier `host: {cores, memMb}` shape. */
export function machineCapacity(m: FleetMachine): FleetCapacity | undefined {
  if (m.capacity) return m.capacity;
  if (m.host && typeof m.host === 'object') return m.host;
  return undefined;
}

/** One card: a physical host and its surfaces, or a machine standing alone. */
export interface HostGroup {
  name: string;
  cores?: number;
  memMb?: number;
  userReserve?: FleetCapacity;
  surfaces: FleetMachine[];
  /** True when the snapshot named no host for it, so the card is the machine's own. */
  standalone: boolean;
}

/**
 * One card per physical host, its surfaces inside in the daemon's order; a machine whose host is
 * not in `hosts` stands alone. Cards come in the order of their first machine, so a host is where
 * its first surface would have been.
 */
export function groupHosts(snapshot: Pick<FleetSnapshot, 'machines' | 'hosts'>): HostGroup[] {
  const hosts = new Map<string, FleetHost>();
  for (const h of snapshot.hosts ?? []) hosts.set(h.name, h);
  const byMachine = new Map<string, FleetMachine>();
  for (const m of snapshot.machines) byMachine.set(m.name, m);

  const memberOf = new Map<string, string>();
  for (const h of hosts.values()) {
    for (const s of h.surfaces ?? []) if (byMachine.has(s)) memberOf.set(s, h.name);
  }
  for (const m of snapshot.machines) {
    const named = machineHostName(m);
    if (named && hosts.has(named) && !memberOf.has(m.name)) memberOf.set(m.name, named);
  }

  const groups: HostGroup[] = [];
  const placed = new Map<string, HostGroup>();
  for (const m of snapshot.machines) {
    const hostName = memberOf.get(m.name);
    if (!hostName) {
      const cap = machineCapacity(m);
      groups.push({ name: m.name, cores: cap?.cores, memMb: cap?.memMb, surfaces: [m], standalone: true });
      continue;
    }
    let g = placed.get(hostName);
    if (!g) {
      const h = hosts.get(hostName)!;
      g = { name: h.name, cores: h.cores, memMb: h.memMb, userReserve: h.userReserve ?? undefined, surfaces: [], standalone: false };
      placed.set(hostName, g);
      groups.push(g);
    }
    g.surfaces.push(m);
  }
  // Surfaces in the host's own order.
  for (const g of placed.values()) {
    const order = hosts.get(g.name)!.surfaces ?? [];
    g.surfaces.sort((a, b) => rank(order, a.name) - rank(order, b.name));
  }
  return groups;
}

function rank(order: readonly string[], name: string): number {
  const i = order.indexOf(name);
  return i < 0 ? order.length : i;
}

// --- Budget bars ---------------------------------------------------------------------------------

export type BarResource = 'cores' | 'memMb' | 'slots';

export type SegmentKind = 'surface' | 'reserve-used' | 'reserve' | 'unattributed' | 'free';

export interface BarSegment {
  kind: SegmentKind;
  /** The surface's machine name for `surface`, else a fixed label. */
  label: string;
  value: number;
  /** Share of the bar, 0..100. */
  percent: number;
  /** Index among the surfaces, for its colour. */
  surfaceIndex?: number;
}

export interface Bar {
  resource: BarResource;
  total: number;
  /** True when the host's capacity is known; else the bar is the sum of what the queues report. */
  capacityKnown: boolean;
  segments: BarSegment[];
  /** The bookings and the user reserve exceed the capacity. Load nobody booked is drawn, and makes nothing overbooked. */
  over: boolean;
}

function sum(values: Array<number | undefined>): number {
  return values.reduce<number>((a, v) => a + (typeof v === 'number' && Number.isFinite(v) ? v : 0), 0);
}

/**
 * What is booked of one resource for work on this surface: its queues' bookings, less what they hold for work on the machine's
 * other surface, plus what that one's queues hold for work here (a WSL queue books a Windows CI job).
 */
export function surfaceBooked(m: FleetMachine, r: BarResource): number {
  const own = sum((m.queues ?? []).map((q) => q.booked?.[r]));
  return r === 'slots' ? own : own - sum((m.queues ?? []).map((q) => q.forPeer?.[r])) + (m.fromPeer?.[r] ?? 0);
}

/** The surface's budget of one resource, summed over its queues. */
export function surfaceBudget(m: FleetMachine, r: BarResource): number {
  return sum((m.queues ?? []).map((q) => q.budget?.[r]));
}

/**
 * Load nobody booked on a surface. It is measured machine-wide, so every queue repeats it: the
 * largest report is the surface's, never their sum.
 */
export function surfaceUnattributed(m: FleetMachine, r: 'cores' | 'memMb'): number {
  return Math.max(0, ...(m.queues ?? []).map((q: FleetQueue) => q.unattributed?.[r] ?? 0));
}

/**
 * A host's bar for one resource: a segment per surface's bookings, the user reserve (the part of it
 * the user's own load is using, then the rest), unattributed load beyond the reserve, and free.
 * Slots are a count of admissions, with no reserve and no unattributed load, so their bar is the
 * surfaces' slot budgets. Returns null when there is nothing to draw (no slots budgeted anywhere).
 */
export function hostBar(group: HostGroup, r: BarResource): Bar | null {
  const surfaces = group.surfaces;
  const booked = surfaces.map((m) => surfaceBooked(m, r));
  const segments: Omit<BarSegment, 'percent'>[] = surfaces.map((m, i) => ({
    kind: 'surface', label: m.name, value: booked[i], surfaceIndex: i
  }));

  let reserve = 0;
  let unattributed = 0;
  let capacity: number | undefined;
  if (r === 'slots') {
    const budget = sum(surfaces.map((m) => surfaceBudget(m, 'slots')));
    if (budget <= 0 && sum(booked) <= 0) return null;
    capacity = budget;
  } else {
    reserve = Math.max(0, group.userReserve?.[r] ?? 0);
    unattributed = sum(surfaces.map((m) => surfaceUnattributed(m, r)));
    capacity = group[r];
    if (capacity === undefined || !(capacity > 0)) {
      const budget = sum(surfaces.map((m) => surfaceBudget(m, r)));
      if (budget <= 0 && sum(booked) <= 0 && reserve <= 0 && unattributed <= 0) return null;
      capacity = undefined;
    }
  }

  // The user's own load eats into the reserve first; only what is beyond it is drawn apart.
  const reserveUsed = Math.min(reserve, unattributed);
  const beyond = unattributed - reserveUsed;
  if (reserveUsed > 0) segments.push({ kind: 'reserve-used', label: 'your load (reserve)', value: reserveUsed });
  if (reserve - reserveUsed > 0) segments.push({ kind: 'reserve', label: 'user reserve', value: reserve - reserveUsed });
  if (beyond > 0) segments.push({ kind: 'unattributed', label: 'unattributed', value: beyond });

  const used = sum(segments.map((s) => s.value));
  const capacityKnown = capacity !== undefined;
  const total = capacityKnown
    ? capacity!
    : r === 'slots' ? used : used + sum(surfaces.map((m) => Math.max(0, surfaceBudget(m, r) - surfaceBooked(m, r))));
  const free = Math.max(0, total - used);
  if (free > 0) segments.push({ kind: 'free', label: 'free', value: free });

  const scale = Math.max(total, used);
  return {
    resource: r,
    total,
    capacityKnown,
    over: sum(booked) + reserve > total + 1e-9,
    segments: segments
      .filter((s) => s.value > 0)
      .map((s) => ({ ...s, percent: scale > 0 ? (s.value / scale) * 100 : 0 }))
  };
}

/** A surface's colour in its host's bar and swatches, by its place among the host's surfaces. */
const SURFACE_COLORS = ['var(--accent)', 'var(--accent-cyan)', 'var(--category-accent)', 'var(--obj-process)'];

export function surfaceColor(index: number): string {
  return SURFACE_COLORS[((index % SURFACE_COLORS.length) + SURFACE_COLORS.length) % SURFACE_COLORS.length];
}

const RESOURCE_NAME: Record<BarResource, string> = { cores: 'Cores', memMb: 'Memory', slots: 'Slots' };

export function amountText(r: BarResource, v: number): string {
  return r === 'memMb' ? memText(v) : coresText(v);
}

/** What the bar's surfaces have booked, without the reserve and the load beside it. */
export function barBooked(bar: Bar): number {
  return sum(bar.segments.filter((s) => s.kind === 'surface').map((s) => s.value));
}

/** The bar in words, for its accessible name and tooltip. */
export function barDescription(bar: Bar): string {
  const parts = bar.segments.map((s) => `${s.label} ${amountText(bar.resource, s.value)}`);
  const total = `${amountText(bar.resource, bar.total)}${bar.capacityKnown ? '' : ' budgeted'}`;
  return `${RESOURCE_NAME[bar.resource]} ${total}: ${parts.join(', ')}${bar.over ? ' (over capacity)' : ''}`;
}

export function resourceName(r: BarResource): string {
  return RESOURCE_NAME[r];
}

// --- Allocations ---------------------------------------------------------------------------------

/** The name to show for a run: its name, its program, else its kind. */
export function allocationTitle(a: FleetAllocation): string {
  return a.name || a.program || a.labels?.kind || a.kind || a.id;
}

/** What a run is a part of: "inside unit tests", or '' when it runs on its own or the run around it is not listed. */
export function allocationInside(a: FleetAllocation, all: readonly FleetAllocation[]): string {
  const outer = a.tmanParentId ? all.find((x) => x.machine === a.machine && (x.tmanId || x.id) === a.tmanParentId && x !== a) : undefined;
  return outer ? `inside ${outer.agentLabel || allocationTitle(outer)}` : '';
}

/** The agent a run belongs to, by the labels the daemon attached. */
export function allocationAgent(a: FleetAllocation): string {
  return a.agentLabel || a.labels?.agent || a.owner?.name || '';
}

const OVERUSE_STAGE: Record<string, string> = {
  started: 'over booking',
  told: 'agent notified',
  replied: 'agent replied',
  asked: 'asked you',
  left: 'left to finish',
  raised: 'booking raised',
  watching: 'harms nothing, nobody messaged',
  cancelling: 'cancelling',
};

const OVERUSE_ESCALATED: Record<string, string> = {
  'no-agent': 'no agent could be told',
  'needs-user': 'its agent asked for you',
  'no-reply': 'its agent did not answer',
  'not-killed': 'its agent said it killed it, but it still runs',
  'oom-risk': 'the machine is running out of memory',
};

/** Why somebody has to step in (the daemon's `OveruseRule.NeedOf`). */
const OVERUSE_NEED: Record<string, string> = {
  waiting: 'other work waits because of it',
  slowed: 'it slows the machine',
  'oom-risk': 'the machine is running out of memory',
};

/**
 * The over-use marker's text: what it uses against what it booked, then where the incident is —
 * "7/2c · agent notified", "7/2c 5.4 GB/1.0 GB · agent replied: finishing", "… · asked you". '' when not over.
 */
export function overuseText(a: FleetAllocation): string {
  const o = a.overuse;
  if (!o) return '';
  const parts = [`${coresText(o.measured)}/${coresText(o.booked)}c`];
  if (o.reasons?.includes('memory') && o.memMb !== undefined) parts.push(`${memText(o.memMb)}/${memText(o.bookedMemMb)}`);
  // `auto`: BeagleTerm handled it without asking anyone (the daemon's AutoHandlingOf); the marker says so.
  const stage = (OVERUSE_STAGE[o.stage] ?? o.stage) + (o.auto && o.stage === 'raised' ? ' automatically' : '');
  return `${parts.join(' ')} · ${o.stage === 'replied' && o.reply ? `${stage}: ${o.reply}` : stage}`;
}

const STUCK_STAGE: Record<string, string> = {
  started: 'its agent could not be told yet',
  told: 'its agent was told',
  replied: 'its agent replied',
  asked: 'asked you',
  left: 'you left it held',
};

/** "looks stuck for 9h · its agent was told · 2 waiting": a lease the daemon marked, for its chip. '' when not marked. */
export function stuckText(a: FleetAllocation, now: number): string {
  const s = a.stuck;
  if (!s) return '';
  const parts = [`looks stuck for ${ageText(s.since, now)}`, STUCK_STAGE[s.stage] ?? s.stage];
  if (s.stage === 'replied' && s.reply) parts[1] += `: ${s.reply}`;
  if (s.waiting) parts.push(`${s.waiting} waiting`);
  return parts.join(' · ');
}

/** The chip's tooltip: who holds it, what was seen and since when, and its agent's answer. */
export function stuckTitle(a: FleetAllocation, now: number): string {
  const s = a.stuck;
  if (!s) return '';
  const lines = [s.measured
    ? `The command holding ${a.machine} has done nothing since ${clockText(s.since, now)}: no CPU, nothing read or written, no run of its own`
    : `Nothing has run on ${a.machine} since ${clockText(s.since, now)}`];
  if (a.owner) lines.push(`held by ${a.owner.name ?? a.owner.processId ?? 'an unknown terminal'} on ${a.owner.host}`);
  if (s.replyNote) lines.push(`"${s.replyNote}"`);
  if (s.escalated) lines.push(`asked you: ${OVERUSE_ESCALATED[s.escalated] ?? s.escalated}`);
  lines.push(`incident ${s.incident}`);
  return lines.join('\n');
}

/** The marker's tooltip: the incident, its agent's answer and why it reached the user. */
export function overuseTitle(a: FleetAllocation): string {
  const o = a.overuse;
  if (!o) return '';
  const lines = [`Using ${coresText(o.measured)} cores against ${coresText(o.booked)} booked`];
  if (o.memMb !== undefined) lines[0] += `, ${memText(o.memMb)} against ${memText(o.bookedMemMb) || 'none'} booked`;
  if (o.incident) lines.push(`incident ${o.incident}`);
  if (o.need) lines.push(OVERUSE_NEED[o.need] ?? o.need);
  if (o.ownerAddress ?? o.owner) lines.push(`agent ${o.ownerAddress ?? o.owner}${o.reply ? ` answered ${o.reply}` : ''}`);
  if (o.replyNote) lines.push(`"${o.replyNote}"`);
  if (o.escalated) lines.push(`asked you: ${OVERUSE_ESCALATED[o.escalated] ?? o.escalated}`);
  if (o.auto) lines.push('nobody was messaged: it harms nothing');
  return lines.join('\n');
}

/**
 * "started by <project> · <agent> %N" for a run the daemon traced; "started by <terminal> on <host>" when it knows
 * only the terminal; "origin unknown" when it looked and found nothing; '' before it has looked.
 */
export function allocationOrigin(a: FleetAllocation): string {
  const o = a.origin;
  if (!o) return '';
  if (o.method === 'unknown' && !o.processId) return 'origin unknown';
  const who = [o.project, o.agent].filter(Boolean).join(' · ');
  const pane = o.pane ? ` ${o.pane}` : '';
  if (who) return `started by ${who}${pane}`;
  const name = o.name || o.processId?.slice(0, 8) || '';
  if (!name) return 'origin unknown';
  return `started by ${name}${pane}${o.host ? ` on ${o.host}` : ''}`;
}

/** How an origin was found, for its tooltip. */
export function allocationOriginTitle(a: FleetAllocation): string {
  const o = a.origin;
  if (!o) return '';
  const how: Record<string, string> = {
    label: 'its labels',
    ancestry: 'its environment on its host',
    'ssh-socket': 'the ssh connection it arrived on',
    unknown: 'nothing it carries'
  };
  const where = o.host ? ` · host ${o.host}` : '';
  const term = o.processId ? ` · terminal ${o.processId}` : '';
  return `Found by ${how[o.method] ?? o.method}${where}${term}`;
}

/** Labels to show as chips: the ones already in their own column are left out. */
export function allocationChips(a: FleetAllocation): Array<[string, string]> {
  const hidden = new Set(['kind', 'agent', 'origin']);
  return Object.entries(a.labels ?? {}).filter(([k]) => !hidden.has(k));
}

/**
 * What the window may offer for a run. The daemon says, in `actions`; an older daemon that does not
 * gets Cancel on anything not yet exited and no Unreserve, and the daemon still refuses what it
 * would not do — the refusal is shown.
 */
export function allocationActions(a: FleetAllocation): FleetAction[] {
  if (Array.isArray(a.actions)) return a.actions;
  return a.state === 'exited' ? [] : ['cancel'];
}

export interface AllocationFilter {
  kind?: string;
  machine?: string;
  agent?: string;
  state?: string;
  text?: string;
}

export function filterAllocations(rows: readonly FleetAllocation[], f: AllocationFilter): FleetAllocation[] {
  const text = f.text?.trim().toLowerCase() ?? '';
  return rows.filter((a) =>
    (!f.kind || a.kind === f.kind)
    && (!f.machine || a.machine === f.machine)
    && (!f.agent || allocationAgent(a) === f.agent)
    && (!f.state || a.state === f.state)
    && (!text || [allocationTitle(a), a.program, a.machine, allocationAgent(a), a.kind, ...Object.values(a.labels ?? {})]
      .some((v) => (v ?? '').toLowerCase().includes(text))));
}

export type AllocationSortKey = 'title' | 'kind' | 'machine' | 'agent' | 'state' | 'cores' | 'memMb' | 'slots' | 'peak' | 'position' | 'age';

/** Waiting first (by position), then running, then the rest: the default order. */
const STATE_ORDER: Record<string, number> = { waiting: 0, queued: 1, admitted: 2, running: 3, held: 4, exited: 5 };

function sortValue(a: FleetAllocation, key: AllocationSortKey, now: number): string | number {
  switch (key) {
    case 'title': return allocationTitle(a).toLowerCase();
    case 'kind': return a.kind ?? '';
    case 'machine': return a.machine ?? '';
    case 'agent': return allocationAgent(a).toLowerCase();
    case 'state': return STATE_ORDER[a.state] ?? 9;
    case 'cores': return a.cores ?? -1;
    case 'memMb': return a.memMb ?? -1;
    case 'slots': return a.slots ?? -1;
    case 'peak': return a.peakMemMb ?? a.peakCores ?? -1;
    case 'position': return a.position ?? Number.MAX_SAFE_INTEGER;
    case 'age': return now - (toMs(a.admittedAt) ?? toMs(a.queuedAt) ?? now);
  }
}

export function sortAllocations(
  rows: readonly FleetAllocation[], key: AllocationSortKey | null, dir: 'asc' | 'desc', now: number
): FleetAllocation[] {
  const indexed = rows.map((a, i) => ({ a, i }));
  indexed.sort((x, y) => {
    if (key === null) {
      const s = (STATE_ORDER[x.a.state] ?? 9) - (STATE_ORDER[y.a.state] ?? 9);
      return s || (x.a.position ?? 0) - (y.a.position ?? 0) || x.i - y.i;
    }
    const vx = sortValue(x.a, key, now);
    const vy = sortValue(y.a, key, now);
    const c = typeof vx === 'number' && typeof vy === 'number' ? vx - vy : compareNames(String(vx), String(vy));
    return (dir === 'asc' ? c : -c) || x.i - y.i;
  });
  return indexed.map(({ a }) => a);
}

/** The distinct values of a field, sorted, for a filter's options. */
export function distinct(values: Array<string | undefined>): string[] {
  return [...new Set(values.filter((v): v is string => !!v))].sort(compareNames);
}

/** "Cancel “tman gate” (agent fleet-panel) on buildhost3?" — what the confirm names. */
export function cancelQuestion(a: FleetAllocation): string {
  const agent = allocationAgent(a);
  const what = a.state === 'waiting' || a.state === 'queued' ? 'its place in the queue' : 'what it is running';
  return `Cancel "${allocationTitle(a)}"${agent ? ` (agent ${agent})` : ''} on ${a.machine}? This ends ${what}.`;
}

// --- Agents --------------------------------------------------------------------------------------

export interface AgentNode {
  agent: FleetAgent;
  children: AgentNode[];
  allocations: FleetAllocation[];
}

/**
 * Agents as a forest: an agent whose parent is not in the snapshot is a root. Children come from
 * `childIds` and from `parentId`, whichever the daemon filled; a cycle is cut where it closes.
 */
export function agentTree(snapshot: Pick<FleetSnapshot, 'agents' | 'allocations'>): AgentNode[] {
  const byId = new Map(snapshot.agents.map((a) => [a.id, a]));
  const allocById = new Map(snapshot.allocations.map((a) => [a.id, a]));
  const childrenOf = new Map<string, string[]>();
  const hasParent = new Set<string>();
  const link = (parent: string, child: string) => {
    if (!byId.has(parent) || !byId.has(child) || parent === child) return;
    const list = childrenOf.get(parent) ?? [];
    if (!list.includes(child)) list.push(child);
    childrenOf.set(parent, list);
    hasParent.add(child);
  };
  for (const a of snapshot.agents) {
    for (const c of a.childIds ?? []) link(a.id, c);
    if (a.parentId) link(a.parentId, a.id);
  }

  const seen = new Set<string>();
  const build = (a: FleetAgent): AgentNode => {
    seen.add(a.id);
    return {
      agent: a,
      allocations: (a.allocationIds ?? []).map((id) => allocById.get(id)).filter((x): x is FleetAllocation => !!x),
      children: (childrenOf.get(a.id) ?? [])
        .filter((id) => !seen.has(id))
        .map((id) => build(byId.get(id)!))
    };
  };
  const roots = snapshot.agents.filter((a) => !hasParent.has(a.id)).map(build);
  // Whatever a cycle left unreached still gets a row.
  for (const a of snapshot.agents) if (!seen.has(a.id)) roots.push(build(a));
  return roots;
}

// --- Summary -------------------------------------------------------------------------------------

const LIVE = new Set(['admitted', 'running', 'held']);
const WAITING = new Set(['waiting', 'queued']);

/**
 * The dock's line: "hub 3/4 agents · buildhost3 2 running · 1 waiting". A machine with an agent slot
 * budget says its slots; one with live runs says how many, else that it is leased; a machine that cannot be read says so;
 * an idle healthy one says nothing. Null when there is nothing to say.
 */
export function fleetSummary(snapshot: FleetSnapshot | null, now: number = Date.now()): string | null {
  if (!snapshot || snapshot.machines.length === 0) return null;
  const parts: string[] = [];
  for (const m of snapshot.machines) {
    if (m.state === 'unreachable' || m.state === 'stale') {
      parts.push(`${m.name} ${offlineShort(m, now) ?? m.state}`);
      continue;
    }
    const slotBudget = surfaceBudget(m, 'slots');
    if (slotBudget > 0) {
      parts.push(`${m.name} ${coresText(surfaceBooked(m, 'slots'))}/${coresText(slotBudget)} agents`);
      continue;
    }
    const running = snapshot.allocations.filter((a) => a.machine === m.name && a.group && LIVE.has(a.state)).length;
    if (running > 0) parts.push(`${m.name} ${running} running`);
    else if (snapshot.allocations.some((a) => a.machine === m.name && a.source === 'lease' && LIVE.has(a.state))) parts.push(`${m.name} leased`);
  }
  // An agent waiting for a slot is no run, but it is waiting all the same.
  const waiting = snapshot.allocations.filter((a) => (a.group || a.kind === 'agent' || a.kind === 'subagent') && WAITING.has(a.state)).length;
  if (waiting > 0) parts.push(`${waiting} waiting`);
  return parts.length > 0 ? parts.join(' · ') : 'all idle';
}

/** The runs of a machine: what the daemon put in a group (not a container's standing hold, a service, or a run inside another). */
export function machineRunCounts(snapshot: FleetSnapshot, machine: string): { running: number; waiting: number } {
  let running = 0;
  let waiting = 0;
  for (const a of snapshot.allocations) {
    if (a.machine !== machine || !a.group) continue;
    if (LIVE.has(a.state)) running++;
    else if (WAITING.has(a.state)) waiting++;
  }
  return { running, waiting };
}

// --- Run history (fleet:stats) -------------------------------------------------------------------

/** The daemon's trend verdict in words (FleetRunStats.Trend decides it). */
export const TREND_TEXT: Record<string, string> = {
  'more-efficient': 'More efficient: more work done without clearly longer waits, or the same work with clearly shorter ones',
  'less-efficient': 'Less efficient: clearly longer waits without more work done',
  mixed: 'Mixed: more work but longer waits, or less work with shorter waits',
  steady: 'Steady: no more work than before, and about the same waits',
  'not-comparable': "Can't tell yet: older days may count containers' holds as runs, and the answer depends on how many",
  'not-enough-data': 'Not enough history yet to call a trend'
};

/** A wait in seconds as "0s", "42s", "5m", "1h 8m"; "–" when there was none. */
export function waitText(seconds: number | undefined | null): string {
  if (seconds === undefined || seconds === null || !Number.isFinite(seconds)) return '–';
  const s = Math.round(seconds);
  if (s < 60) return `${s}s`;
  const m = Math.round(s / 60);
  if (m < 60) return `${m}m`;
  return `${Math.floor(m / 60)}h ${m % 60}m`;
}

/** 0.234 → "23%"; "–" when unknown. */
export function shareText(v: number | undefined | null): string {
  return v === undefined || v === null || !Number.isFinite(v) ? '–' : `${Math.round(v * 100)}%`;
}

/** "62%", or "unknown": what a machine does now is never a dash that reads as nothing. "–" from a daemon that does not say. */
export function busyText(busy: FleetBusy | undefined): string {
  if (!busy) return '–';
  return busy.state === 'measured' ? shareText(busy.share) : 'unknown';
}

/**
 * A day's fleet faults as the daemon split them: "3", or "3+5?" when it also holds failures from before runs were
 * classified (failing tests and fleet faults together, which nothing can split now). An older daemon that sends no
 * `fleetFaults` has only those. This draws the daemon's numbers; it decides nothing.
 */
export function faultsText(d: { failures: number; fleetFaults?: number; unclassifiedFailures?: number }): string {
  const faults = d.fleetFaults ?? 0;
  const unsplit = d.fleetFaults === undefined ? d.failures : (d.unclassifiedFailures ?? 0);
  return unsplit > 0 ? `${faults}+${unsplit}?` : String(faults);
}

/** The daemon's infra causes as "queue-timeout 3, lost 1", largest first. */
export function causesText(causes: Record<string, number> | undefined): string {
  return Object.entries(causes ?? {}).sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0])).map(([k, n]) => `${k} ${n}`).join(', ');
}

/** 2.14 → "2.1x" (booked over used); "–" when unknown. */
export function ratioText(v: number | undefined | null): string {
  return v === undefined || v === null || !Number.isFinite(v) ? '–' : `${upTo(v, 1)}x`;
}

export interface StatsChartBar {
  date: string;
  x: number;
  width: number;
  /** The runs bar: its top and height. */
  y: number;
  height: number;
  runs: number;
}

export interface StatsChart {
  bars: StatsChartBar[];
  /** The p90 wait as a polyline over the bars' centres (`M…L…`, broken where a day had no wait). */
  waitPath: string;
  maxRuns: number;
  maxWait: number;
}

/**
 * The efficiency chart's geometry, `width` × `height`: one bar per day for its runs (scaled to the busiest
 * day), and the day's p90 queue wait as a line on its own scale. Pure arrangement of the daemon's days.
 */
export function statsChart(days: readonly FleetRunDay[], width: number, height: number, pad = 2): StatsChart {
  const n = days.length;
  const maxRuns = Math.max(1, ...days.map((d) => d.runs));
  const maxWait = Math.max(1, ...days.map((d) => d.waitP90Seconds ?? 0));
  if (n === 0) return { bars: [], waitPath: '', maxRuns, maxWait };
  const slot = (width - 2 * pad) / n;
  const inner = height - 2 * pad;
  const r1 = (v: number) => Math.round(v * 10) / 10;
  const bars = days.map((d, i) => {
    const h = (d.runs / maxRuns) * inner;
    return { date: d.date, x: r1(pad + i * slot + slot * 0.15), width: r1(slot * 0.7), y: r1(height - pad - h), height: r1(h), runs: d.runs };
  });
  let waitPath = '';
  let drawing = false;
  days.forEach((d, i) => {
    const w = d.waitP90Seconds;
    if (w === undefined || w === null) { drawing = false; return; }
    const x = r1(pad + (i + 0.5) * slot);
    const y = r1(height - pad - (w / maxWait) * inner);
    waitPath += `${drawing ? 'L' : 'M'}${x} ${y}`;
    drawing = true;
  });
  return { bars, waitPath, maxRuns, maxWait };
}
