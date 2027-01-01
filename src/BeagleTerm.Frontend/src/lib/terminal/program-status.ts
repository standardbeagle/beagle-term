/**
 * A terminal's program-status records — the Program Status Protocol (OSC 7501, docs/features/program-status.md),
 * plus the aliases the daemon maps onto it (`OSC 9;4`, `OSC 1337;BeagleState=` / `BeagleStatus=`). DISPLAY ONLY.
 *
 * The daemon owns them (ProgramStatus.cs: the parser, the record set, the lifecycle on exit / prompt / reset)
 * and sends them with the process's activity (`process:activity` → `programStatus`, root first). What they mean
 * for the activity state — blocked is needs-input, working is working — the daemon has already decided; this
 * module only shapes them for a card. Everything in a record is untrusted text from a program: re-checked and
 * bounded here, rendered as text, never markup, and nothing in it is ever acted on.
 */
import { sanitizeTerminalText } from './user-vars';

export type ProgramStatusState = 'idle' | 'working' | 'done' | 'blocked' | 'error';
export type ProgramStatusKind = 'permission' | 'question' | 'auth';

export interface ProgramStatusRecord {
  /** The record's path (`build/test`); null for the root record. */
  id: string | null;
  state: ProgramStatusState;
  kind?: ProgramStatusKind;
  /** 0-100 with working / blocked; absent is indeterminate. */
  progress?: number;
  /** Its own app, or the nearest ancestor's (the daemon resolves inheritance). */
  app?: string;
  title?: string;
  msg?: string;
  /** Epoch ms (daemon clock) of the report that made it. */
  at: number;
  /** `osc7501`, or the alias that made it: `beagle-state`, `beagle-status`, `osc9-4`, `notification`, `bell`. */
  source?: string;
}

/** The daemon holds 256; a card never needs more than this many. */
export const MAX_RECORDS = 256;
export const MAX_TITLE = 192;
export const MAX_MSG = 2048;
const STATES = new Set<string>(['idle', 'working', 'done', 'blocked', 'error']);
const KINDS = new Set<string>(['permission', 'question', 'auth']);
const ID = /^[A-Za-z0-9_.+-]{1,32}(\/[A-Za-z0-9_.+-]{1,32}){0,7}$/;
const APP = /^[A-Za-z0-9_.+-]{1,32}$/;
// Invisible formatting beyond what sanitizeTerminalText strips: zero-width space, word joiner and friends, BOM.
const INVISIBLE = /[\u200b\u00ad\ufeff\u180e\u2060-\u2064]/g;

function text(v: unknown, max: number): string | undefined {
  if (typeof v !== 'string') return undefined;
  const clean = sanitizeTerminalText(v.replace(INVISIBLE, '').replace(/[\u2028\u2029]/g, ' '), max);
  return clean || undefined;
}

/** The records a wire payload carries, checked and bounded, or undefined when there are none. */
export function readProgramStatus(raw: unknown): ProgramStatusRecord[] | undefined {
  if (!Array.isArray(raw)) return undefined;
  const out: ProgramStatusRecord[] = [];
  const seen = new Set<string>();
  for (const r of raw) {
    if (out.length >= MAX_RECORDS) break;
    if (!r || typeof r !== 'object') continue;
    const o = r as Record<string, unknown>;
    const id = o.id === null || o.id === undefined ? null : typeof o.id === 'string' && ID.test(o.id) ? o.id : undefined;
    if (id === undefined || typeof o.state !== 'string' || !STATES.has(o.state)) continue;
    const key = id ?? '';
    if (seen.has(key)) continue;
    seen.add(key);
    const holds = o.state === 'working' || o.state === 'blocked';
    const progress = holds && typeof o.progress === 'number' && Number.isInteger(o.progress) && o.progress >= 0 && o.progress <= 100
      ? o.progress : undefined;
    const kind = o.state === 'blocked' && typeof o.kind === 'string' && KINDS.has(o.kind) ? (o.kind as ProgramStatusKind) : undefined;
    const app = typeof o.app === 'string' && APP.test(o.app) ? o.app : undefined;
    const title = text(o.title, MAX_TITLE);
    const msg = text(o.msg, MAX_MSG);
    out.push({
      id,
      state: o.state as ProgramStatusState,
      ...(kind ? { kind } : {}),
      ...(progress !== undefined ? { progress } : {}),
      ...(app ? { app } : {}),
      ...(title ? { title } : {}),
      ...(msg ? { msg } : {}),
      at: typeof o.at === 'number' && Number.isFinite(o.at) ? o.at : 0,
      ...(typeof o.source === 'string' && /^[a-z0-9-]{1,16}$/.test(o.source) ? { source: o.source } : {})
    });
  }
  return out.length > 0 ? out : undefined;
}

/** Two record lists say the same thing, in the same order. */
export function sameProgramStatus(a?: ProgramStatusRecord[], b?: ProgramStatusRecord[]): boolean {
  if (a === b) return true;
  if (!a || !b || a.length !== b.length) return false;
  return a.every((x, i) => {
    const y = b[i];
    return x.id === y.id && x.state === y.state && x.kind === y.kind && x.progress === y.progress && x.app === y.app
      && x.title === y.title && x.msg === y.msg && x.at === y.at;
  });
}

/** The root record — the program speaking for itself — or undefined. */
export function rootRecord(records: readonly ProgramStatusRecord[] | undefined): ProgramStatusRecord | undefined {
  return records?.find((r) => r.id === null);
}

/** Its line: the message, else the title. */
export function recordLine(r: ProgramStatusRecord): string | undefined {
  return r.msg ?? r.title;
}

/** Whether a record shows a progress bar: working or blocked. Absent `progress` is indeterminate. */
export function showsProgress(r: ProgramStatusRecord | undefined): boolean {
  return r?.state === 'working' || r?.state === 'blocked';
}

const KIND_LABEL: Record<ProgramStatusKind, string> = { permission: 'permission', question: 'question', auth: 'sign-in' };

/** A short word for the state, as a task line's mark reads it out. */
export function stateLabel(r: ProgramStatusRecord): string {
  switch (r.state) {
    case 'blocked': return r.kind ? `needs ${KIND_LABEL[r.kind]}` : 'needs you';
    case 'working': return r.progress !== undefined ? `${r.progress}%` : 'working';
    case 'done': return 'done';
    case 'error': return 'failed';
    default: return 'idle';
  }
}

export interface TaskLine {
  key: string;
  record: ProgramStatusRecord;
  /** The label: the record's title, else its id's last segment. */
  label: string;
  /** What it says beside the label: its msg. */
  detail?: string;
  /** How deep under the root (1 for `build`, 2 for `build/test`) — for an indent. */
  depth: number;
}

/** A card shows this many task lines; the rest are counted. */
export const MAX_TASK_LINES = 4;

/**
 * The child records as task lines, in id order (so a parent is followed by its children). Blocked ones first:
 * those are what the user is owed. Returns the lines to show and how many more there are.
 */
export function taskLines(records: readonly ProgramStatusRecord[] | undefined, max = MAX_TASK_LINES): { lines: TaskLine[]; more: number } {
  const children = (records ?? []).filter((r) => r.id !== null);
  const ordered = [...children.filter((r) => r.state === 'blocked'), ...children.filter((r) => r.state !== 'blocked')];
  const lines = ordered.map((r): TaskLine => {
    const id = r.id as string;
    const last = id.slice(id.lastIndexOf('/') + 1);
    const label = r.title ?? last;
    return { key: id, record: r, label, detail: r.msg, depth: id.split('/').length };
  });
  return { lines: lines.slice(0, max), more: Math.max(0, lines.length - max) };
}
