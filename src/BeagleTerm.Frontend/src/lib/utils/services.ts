/**
 * A host's services as its daemon lists them (`service:list`, docs/features/services.md): long-running programs it keeps
 * running, or that an outside supervisor does. The daemon decides every state; this holds the words, the order and what
 * may be pressed, so the window and the phone never say it differently. No store, no DOM: the phone loads it too.
 */
import { whenWords } from './hooked-items';

/** What the program last said of itself (OSC 7501). */
export interface ServiceWord {
  state: string;
  title?: string | null;
  msg?: string | null;
}

export interface ServiceRow {
  name: string;
  command: string;
  state: string;
  /** False: the user stopped it. */
  enabled: boolean;
  /** Its own supervisor starts and stops it; BeagleTerm only shows it. */
  outside: boolean;
  /** It has an entry in `services.kdl`. False: a program that only stays on; nothing starts it again, and it ends as any terminal. */
  declared: boolean;
  about: string | null;
  processId: string | null;
  startedAt: string | null;
  /** The copy that runs was started because the one before it had ended by itself. */
  restarted: boolean;
  retryAt: string | null;
  lastError: string | null;
  lastErrorAt: string | null;
  lastOutput: string | null;
  says: ServiceWord | null;
  recycling: ServiceRecycling | null;
}

/** tman ends a service and starts it anew by its declared rules, before it does harm. */
export interface ServiceRecycling {
  /** `needs-tman`: nothing here does it. `next-start`: the copy that runs was started without the rules. Null: it has none. */
  state: string | null;
  lastAt: string | null;
  /** age, memory, growth, stall or health. */
  reason: string | null;
  leaks: boolean;
}

const text = (v: unknown): string | null => (typeof v === 'string' && v.trim() ? v : null);

function parseRecycling(raw: unknown): ServiceRecycling | null {
  if (!raw || typeof raw !== 'object') return null;
  const o = raw as Record<string, unknown>;
  const last = o.last && typeof o.last === 'object' ? (o.last as Record<string, unknown>) : {};
  return { state: text(o.state), lastAt: text(last.at), reason: text(last.reason), leaks: !!o.leak };
}

/** Reads a reply's list, dropping what is no service, and what another host runs: that host lists it. */
export function parseServices(raw: unknown): ServiceRow[] {
  if (!Array.isArray(raw)) return [];
  return raw.flatMap((r): ServiceRow[] => {
    if (!r || typeof r !== 'object') return [];
    const o = r as Record<string, unknown>;
    const name = text(o.name);
    const state = text(o.state);
    if (!name || !state || state === 'other-host') return [];
    const says = o.says && typeof o.says === 'object' ? (o.says as Record<string, unknown>) : null;
    return [{
      name, state, command: text(o.command) ?? '', enabled: o.enabled !== false, outside: o.supervisedBy === 'outside', declared: o.supervisedBy !== 'nobody',
      about: text(o.about), processId: text(o.processId), startedAt: text(o.startedAt), restarted: o.restarted === true, retryAt: text(o.retryAt),
      lastError: text(o.lastError), lastErrorAt: text(o.lastErrorAt), lastOutput: text(o.lastOutput),
      says: says && text(says.state) ? { state: says.state as string, title: text(says.title), msg: text(says.msg) } : null,
      recycling: parseRecycling(o.recycling),
    }];
  });
}

const STATE_WORDS: Record<string, string> = {
  pending: 'Starting',
  running: 'Running',
  backoff: 'Crashed, restarting',
  waiting: 'Waiting to start',
  'crash-loop': 'Stopped: keeps crashing',
  missing: 'Command not found',
  unsure: 'May be running',
  ended: 'Ended',
  stopping: 'Stopping',
  stopped: 'Stopped',
};

/** How it is doing: its own words while it runs, else the daemon's state. */
export function serviceWords(s: ServiceRow, now = Date.now()): string {
  if (s.state === 'running' && s.says) {
    const said = s.says.msg ?? s.says.title;
    if (said) return said;
    if (s.says.state === 'blocked') return 'Waiting for you';
    if (s.says.state === 'error') return 'Reports an error';
  }
  const words = STATE_WORDS[s.state] ?? s.state.replace(/-/g, ' ');
  const retry = s.state === 'backoff' ? whenWords(s.retryAt, now) : null;
  return retry ? `${words} ${retry}` : words;
}

/** When this copy started, and whether it replaced one that had ended by itself. Null when none runs. */
export function lastStartWords(s: ServiceRow, now = Date.now()): string | null {
  const when = s.processId ? whenWords(s.startedAt, now) : null;
  return when ? `${s.restarted ? 'Restarted' : 'Started'} ${when}` : null;
}

const RECYCLED_FOR: Record<string, string> = {
  age: 'for its age', memory: 'for its memory', growth: 'because its memory grew', stall: 'because it stood still', health: 'because its health check failed',
};

/** What there is to say of its recycling: the last one, a leak, or that its rules do not work yet. Null when all is said. */
export function recycleWords(s: ServiceRow, now = Date.now()): string | null {
  const r = s.recycling;
  if (!r) return null;
  const when = whenWords(r.lastAt, now);
  return [
    when ? ['Recycled', when, RECYCLED_FOR[r.reason ?? '']].filter(Boolean).join(' ') : null,
    r.leaks ? 'seems to leak memory' : null,
    r.state === 'needs-tman' ? 'not recycled: needs tman' : r.state === 'next-start' ? 'recycled only after a restart' : null,
  ].filter(Boolean).join(' · ') || null;
}

/** It needs the user, or is not doing what it is for: listed first. */
export function inTrouble(s: ServiceRow): boolean {
  if (s.state === 'running') return s.says?.state === 'blocked' || s.says?.state === 'error';
  return ['crash-loop', 'missing', 'unsure', 'backoff'].includes(s.state);
}

/** What may be pressed. The daemon refuses anything else anyway. */
export function serviceActions(s: ServiceRow): ('start' | 'restart' | 'stop')[] {
  if (s.outside || s.state === 'stopping') return [];
  if (!s.declared) return ['stop'];
  return s.enabled ? ['restart', 'stop'] : ['start'];
}

/** What a list tells it by: names are unique among a host's entries only. */
export const serviceId = (s: ServiceRow): string => (s.declared ? s.name : `${s.name}/${s.processId}`);

export function sortServices<T extends ServiceRow>(rows: readonly T[]): T[] {
  return [...rows].sort((a, b) => Number(inTrouble(b)) - Number(inTrouble(a)) || a.name.localeCompare(b.name));
}

export const runningCount = (rows: readonly ServiceRow[]): number => rows.filter((s) => s.state === 'running').length;

/** The one line: `Background · 14 running`. */
export const servicesLine = (rows: readonly ServiceRow[]): string => `Background · ${runningCount(rows) || 'none'} running`;
