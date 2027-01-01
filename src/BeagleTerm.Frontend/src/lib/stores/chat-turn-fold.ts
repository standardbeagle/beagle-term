/**
 * A turn's work fold (design §4.6, D16/D17), as the session daemon reduces it and sends it
 * (`acp:turnFold`, `turnFold` on `acp:attached`). The daemon owns the reduction; this file only
 * READS its snapshot and lays the transcript out around it. Nothing here counts tool calls, decides
 * what folds, or reduces a raw agent event — a second copy of that rule is how the window and the
 * phone would come to disagree (rule single-source-of-truth).
 */
import type { Snippet } from 'svelte';
import type { ChatMessage, ProseMessage, ThinkingEntry, ToolCallEntry } from './ai-chat.svelte';

export type ChatTurnState = 'running' | 'completed' | 'stopped' | 'failed';

export interface ChatTurnFoldCounts {
  tools: number;
  edits: number;
  commands: number;
  commandsFailed: number;
  reads: number;
  searches: number;
  fetches: number;
  other: number;
  failed: number;
  /** Calls the user said no to. Not among the others: nothing was done. */
  denied: number;
  /** Subagents it started. */
  subagents: number;
}

/** A subagent a call started, as far as its agent says: what it does not say is null. */
export interface ChatSubagent {
  name: string | null;
  task: string | null;
  type: string | null;
  /** The agent's own word for how it goes. */
  state: string | null;
}

export interface ChatTurnFoldRow {
  id: string;
  kind: string;
  title: string;
  path?: string;
  /** pending | in_progress | completed | failed | interrupted | denied */
  status: string;
  /** How many text segments began before this call: it sits after segment `afterSeg - 1`. */
  afterSeg: number;
  folded: boolean;
  awaitingUser?: boolean;
  parent?: string;
  /** Terminal ids the call's content names. The agent's word: which are BeagleTerm's is the terminal store's to say. */
  terminals?: string[];
  /** How its command ended, when its agent says. */
  exitCode?: number;
  subagent?: ChatSubagent;
  /** A subagent made this call. Which one, its agent does not say. */
  bySubagent?: boolean;
  ms: number;
}

export interface ChatTurnFoldSegment {
  /** The identity the message holding this prose carries (`segKey`). */
  key: string;
  index: number;
  folded: boolean;
}

export interface ChatTurnFold {
  ordinal: number;
  state: ChatTurnState;
  startedAt: number;
  endedAt: number | null;
  elapsedMs: number;
  counts: ChatTurnFoldCounts;
  latest: { id: string; kind: string; title: string; status: string } | null;
  rows: ChatTurnFoldRow[];
  rowsOmitted: number;
  segments: ChatTurnFoldSegment[];
  /** The fold line sits before the first text segment at or after this index. */
  anchorSegment: number;
  hasFold: boolean;
  awaitingUser: boolean;
  /** When this window received the snapshot (its own clock): a running turn's elapsed counts on from here. */
  receivedAt: number;
}

/** Icon per tool kind: the closed set the daemon types calls as, plus a fallback. */
export const KIND_ICON: Record<string, string> = {
  read: '\u{1F4C4}',
  edit: '\u{270E}',
  delete: '\u{1F5D1}',
  move: '\u{27A1}',
  search: '\u{1F50D}',
  execute: '$',
  think: '\u{1F4AD}',
  fetch: '\u{2193}',
  question: '?',
  plan: '\u{1F5FA}',
  other: '\u{2699}'
};

const STATES: ReadonlySet<string> = new Set(['running', 'completed', 'stopped', 'failed']);

function num(v: unknown, fallback = 0): number {
  return typeof v === 'number' && Number.isFinite(v) ? v : fallback;
}

function str(v: unknown): string | undefined {
  return typeof v === 'string' ? v : undefined;
}

const subagentOf = (raw: Record<string, unknown>): ChatSubagent =>
  ({ name: str(raw.name) ?? null, task: str(raw.task) ?? null, type: str(raw.type) ?? null, state: str(raw.state) ?? null });

/**
 * Reads a fold off the wire, or null when it is not one. Strict about the shape it renders, lenient
 * about the rest: a field it does not know is ignored, a row without an id is dropped.
 */
export function parseTurnFold(raw: unknown, receivedAt = Date.now()): ChatTurnFold | null {
  if (!raw || typeof raw !== 'object') return null;
  const f = raw as Record<string, unknown>;
  const state = str(f.state);
  if (typeof f.ordinal !== 'number' || !state || !STATES.has(state)) return null;
  const c = (f.counts && typeof f.counts === 'object' ? f.counts : {}) as Record<string, unknown>;
  const rows: ChatTurnFoldRow[] = [];
  for (const r of Array.isArray(f.rows) ? f.rows : []) {
    if (!r || typeof r !== 'object') continue;
    const row = r as Record<string, unknown>;
    const id = str(row.id);
    if (!id) continue;
    rows.push({
      id,
      kind: str(row.kind) ?? 'other',
      title: str(row.title) ?? 'tool',
      ...(str(row.path) ? { path: str(row.path) } : {}),
      status: str(row.status) ?? 'completed',
      afterSeg: num(row.afterSeg),
      folded: row.folded === true,
      ...(row.awaitingUser === true ? { awaitingUser: true } : {}),
      ...(str(row.parent) ? { parent: str(row.parent) } : {}),
      ...(Array.isArray(row.terminals) ? { terminals: row.terminals.filter((t): t is string => typeof t === 'string') } : {}),
      ...(typeof row.exitCode === 'number' ? { exitCode: row.exitCode } : {}),
      ...(row.subagent && typeof row.subagent === 'object' ? { subagent: subagentOf(row.subagent as Record<string, unknown>) } : {}),
      ...(row.bySubagent === true ? { bySubagent: true } : {}),
      ms: num(row.ms)
    });
  }
  const segments: ChatTurnFoldSegment[] = [];
  for (const s of Array.isArray(f.segments) ? f.segments : []) {
    if (!s || typeof s !== 'object') continue;
    const seg = s as Record<string, unknown>;
    const key = str(seg.key);
    if (!key) continue;
    segments.push({ key, index: num(seg.index), folded: seg.folded === true });
  }
  const latestRaw = f.latest && typeof f.latest === 'object' ? (f.latest as Record<string, unknown>) : null;
  const latest = latestRaw && str(latestRaw.id)
    ? {
        id: str(latestRaw.id)!,
        kind: str(latestRaw.kind) ?? 'other',
        title: str(latestRaw.title) ?? 'tool',
        status: str(latestRaw.status) ?? 'in_progress'
      }
    : null;
  return {
    ordinal: f.ordinal,
    state: state as ChatTurnState,
    startedAt: num(f.startedAt),
    endedAt: typeof f.endedAt === 'number' ? f.endedAt : null,
    elapsedMs: num(f.elapsedMs),
    counts: {
      tools: num(c.tools),
      edits: num(c.edits),
      commands: num(c.commands),
      commandsFailed: num(c.commandsFailed),
      reads: num(c.reads),
      searches: num(c.searches),
      fetches: num(c.fetches),
      other: num(c.other),
      failed: num(c.failed),
      denied: num(c.denied),
      subagents: num(c.subagents)
    },
    latest,
    rows,
    rowsOmitted: num(f.rowsOmitted),
    segments,
    anchorSegment: num(f.anchorSegment),
    hasFold: f.hasFold === true,
    awaitingUser: f.awaitingUser === true,
    receivedAt
  };
}

/** `41s`, `2m 10s`, `1h 03m`. */
export function formatTurnDuration(ms: number): string {
  const total = Math.max(0, Math.round(ms / 1000));
  if (total < 60) return total + 's';
  const m = Math.floor(total / 60);
  if (m < 60) return m + 'm ' + String(total % 60).padStart(2, '0') + 's';
  return Math.floor(m / 60) + 'h ' + String(m % 60).padStart(2, '0') + 'm';
}

function plural(n: number, one: string, many: string): string {
  return `${n} ${n === 1 ? one : many}`;
}

/**
 * The fold line's words, from the daemon's counts: "Edited 4 files · ran 3 commands (1 failed) ·
 * read 12 files". Only what happened is named; the first part is capitalised.
 */
export function foldCountsText(counts: ChatTurnFoldCounts): string {
  const parts: string[] = [];
  if (counts.edits) parts.push('edited ' + plural(counts.edits, 'file', 'files'));
  if (counts.commands) {
    parts.push('ran ' + plural(counts.commands, 'command', 'commands')
      + (counts.commandsFailed ? ` (${counts.commandsFailed} failed)` : ''));
  }
  if (counts.reads) parts.push('read ' + plural(counts.reads, 'file', 'files'));
  if (counts.searches) parts.push('searched ' + plural(counts.searches, 'time', 'times'));
  if (counts.fetches) parts.push('fetched ' + plural(counts.fetches, 'page', 'pages'));
  if (counts.subagents) parts.push('started ' + plural(counts.subagents, 'subagent', 'subagents'));
  if (counts.other) parts.push('used ' + plural(counts.other, 'other tool', 'other tools'));
  const otherFailed = counts.failed - counts.commandsFailed;
  if (otherFailed > 0) parts.push(`${otherFailed} failed`);
  if (counts.denied) parts.push(`${counts.denied} denied`);
  const text = parts.join(' · ');
  return text ? text[0].toUpperCase() + text.slice(1) : '';
}

/** The share of the turn's calls that edited something, 0..1 — the line's small bar. */
export function editShare(counts: ChatTurnFoldCounts): number {
  return counts.tools > 0 ? Math.min(1, counts.edits / counts.tools) : 0;
}

/** How long the turn has run: settled, as the daemon measured it; running, counted on from receipt. */
export function foldElapsedMs(fold: ChatTurnFold, now: number, live: boolean): number {
  if (fold.state !== 'running' || !live) return fold.elapsedMs;
  return fold.elapsedMs + Math.max(0, now - fold.receivedAt);
}

/**
 * One entry of a laid-out transcript: a message, a thought or a tool call as it is (a subagent's with all the calls made
 * under it), or a turn's fold line with its folded prose.
 */
export type TranscriptItem =
  | { kind: 'message'; message: ProseMessage }
  | { kind: 'thinking'; thought: ThinkingEntry }
  | { kind: 'call'; call: ToolCallEntry; nested: ToolCallEntry[] }
  | { kind: 'fold'; key: string; fold: ChatTurnFold; folded: ProseMessage[] };

/**
 * Lays a transcript out around its turns' folds (D17: your message, the work, the answer). Each fold
 * goes before the first of its turn's messages whose segment is at or after the fold's anchor —
 * or at its turn's marker message, whichever comes first — and every message the fold folds is
 * moved inside it. Messages no fold names are left exactly where they are, so a transcript the
 * daemon sent no folds for (an older one) renders as it always did.
 */
export function layoutTranscript(messages: ChatMessage[], folds: Record<string, ChatTurnFold>): TranscriptItem[] {
  const nested = callsUnder(messages);
  const bySegment = new Map<string, { turnKey: string; fold: ChatTurnFold; seg: ChatTurnFoldSegment }>();
  for (const [turnKey, fold] of Object.entries(folds)) {
    for (const seg of fold.segments) bySegment.set(seg.key, { turnKey, fold, seg });
  }

  const folded = new Map<string, ProseMessage[]>();
  for (const m of messages) {
    if (m.role === 'tools' || m.role === 'tool' || m.role === 'thinking') continue;
    const ref = m.segKey ? bySegment.get(m.segKey) : undefined;
    if (ref?.seg.folded) {
      const list = folded.get(ref.turnKey) ?? [];
      list.push(m);
      folded.set(ref.turnKey, list);
    }
  }

  const items: TranscriptItem[] = [];
  const placed = new Set<string>();
  const place = (turnKey: string, fold: ChatTurnFold) => {
    if (placed.has(turnKey) || !fold.hasFold) return;
    placed.add(turnKey);
    items.push({ kind: 'fold', key: turnKey, fold, folded: folded.get(turnKey) ?? [] });
  };

  for (const m of messages) {
    if (m.role === 'tools') {
      // A marker: where the turn's work began on the wire. Renders nothing of its own.
      const fold = m.turnKey ? folds[m.turnKey] : undefined;
      if (fold && m.turnKey) place(m.turnKey, fold);
      continue;
    }
    if (m.role === 'thinking') { items.push(itemOf(m, () => ({ kind: 'thinking', thought: m }))); continue; }
    if (m.role === 'tool') {
      const under = nested.get(m.id);
      if (under) items.push(callItem(m, under));
      continue;
    }
    const ref = m.segKey ? bySegment.get(m.segKey) : undefined;
    if (ref && ref.seg.index >= ref.fold.anchorSegment) place(ref.turnKey, ref.fold);
    if (ref?.seg.folded) continue;
    items.push(itemOf(m, () => ({ kind: 'message', message: m })));
  }
  return items;
}

/** The item last made for an entry. The same one again tells the page that nothing of it needs painting. */
const madeFor = new WeakMap<ChatMessage, TranscriptItem>();

function itemOf(entry: ChatMessage, make: () => TranscriptItem): TranscriptItem {
  let item = madeFor.get(entry);
  if (!item) madeFor.set(entry, (item = make()));
  return item;
}

function callItem(call: ToolCallEntry, nested: ToolCallEntry[]): TranscriptItem {
  const made = madeFor.get(call);
  if (made?.kind === 'call' && made.nested.length === nested.length && made.nested.every((c, i) => c === nested[i])) return made;
  const item: TranscriptItem = { kind: 'call', call, nested };
  madeFor.set(call, item);
  return item;
}

/** Each of the agent's own calls with those its subagents made, at any depth. A call whose parent is gone from the view stands alone. */
function callsUnder(messages: ChatMessage[]): Map<string, ToolCallEntry[]> {
  const top = new Map<string, string>();
  const under = new Map<string, ToolCallEntry[]>();
  for (const m of messages) {
    if (m.role !== 'tool') continue;
    const root = m.parentId !== undefined ? top.get(m.parentId) : undefined;
    top.set(m.id, root ?? m.id);
    if (root === undefined) under.set(m.id, []);
    else under.get(root)!.push(m);
  }
  return under;
}

/**
 * The fold's expanded body, in the order it happened: the folded prose and the folded calls, each
 * prose passage before the calls that came after it.
 */
export type FoldEntry = { kind: 'text'; message: ChatMessage } | { kind: 'row'; row: ChatTurnFoldRow };

export function foldEntries(fold: ChatTurnFold, folded: ChatMessage[]): FoldEntry[] {
  const segIndex = new Map(fold.segments.map((s) => [s.key, s.index]));
  const texts = folded
    .map((message) => ({ message, index: segIndex.get(('segKey' in message && message.segKey) || '') ?? Number.MAX_SAFE_INTEGER }))
    .sort((a, b) => a.index - b.index);
  const entries: FoldEntry[] = [];
  let t = 0;
  for (const row of fold.rows) {
    if (!row.folded) continue;
    while (t < texts.length && texts[t].index < row.afterSeg) entries.push({ kind: 'text', message: texts[t++].message });
    entries.push({ kind: 'row', row });
  }
  while (t < texts.length) entries.push({ kind: 'text', message: texts[t++].message });
  return entries;
}

/** Who a subagent is, in the words its agent gave: its name, else what kind it is. */
export const subagentName = (s: ChatSubagent): string => s.name ?? s.type ?? 'Subagent';

/** How a subagent does, for its row. An agent that never says when one ends must not look as if it were done. */
export function subagentState(s: ChatSubagent): string {
  switch (s.state) {
    case null: return 'started, its end is not reported';
    case 'in_progress': case 'pending': return 'working';
    case 'completed': return 'done';
    case 'pendingInit': return 'starting';
    default: return s.state.replace(/[a-z](?=[A-Z])/g, '$& ').replace(/_/g, ' ').toLowerCase();
  }
}

/** Who asks, when a subagent makes the call: by name where there is only one it can be. Null when the agent itself does, or is not known to have another do it. */
export function askedBy(folds: ChatTurnFold[], callId: string | undefined): string | null {
  const rows = folds.flatMap((f) => f.rows);
  if (!callId || !rows.some((r) => r.id === callId && r.bySubagent)) return null;
  const known = rows.flatMap((r) => (r.subagent ? [r.subagent] : []));
  if (known.length === 1) return subagentName(known[0]) + (known[0].task ? `: ${known[0].task}` : '');
  return known.length ? `one of ${known.map(subagentName).join(', ')} (the agent does not say which)` : 'one the agent does not name';
}

/** What a provider shows under a fold's rows: what an ACP agent's call brought, and its terminals. */
export interface FoldRowDetail {
  /** The row has something to show. */
  has: (row: ChatTurnFoldRow) => boolean;
  /** It is still going (a command still running), whatever the call's own status says. */
  live: (row: ChatTurnFoldRow) => boolean;
  /** It is to be read, not looked up: open until the user folds it. */
  stands?: (row: ChatTurnFoldRow) => boolean;
  view: Snippet<[ChatTurnFoldRow]>;
}

/**
 * The fold with the rows whose detail is live standing in front: a call the agent finished, or a turn that ended,
 * can leave a command running, which the user may want to watch or stop. It folds away once the command ends.
 */
export function keepLiveRowsStanding(fold: ChatTurnFold, live: ((row: ChatTurnFoldRow) => boolean) | undefined): ChatTurnFold {
  if (!live || !fold.rows.some((r) => r.folded && live(r))) return fold;
  return { ...fold, rows: fold.rows.map((r) => (r.folded && live(r) ? { ...r, folded: false } : r)) };
}

/** The rows that are never folded: a failure, a call waiting on the user, an agent's question, the running call. */
export function standingRows(fold: ChatTurnFold): ChatTurnFoldRow[] {
  return fold.rows.filter((r) => !r.folded);
}
