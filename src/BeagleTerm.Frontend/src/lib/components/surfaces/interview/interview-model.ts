/**
 * The interview's data and answers, apart from any DOM (docs/features/surfaces.md, Apps).
 *
 * beaglectl owns the conversation: it posts each round as a frame surface's data (`app:
 * "beagle-interview/1"`, `round`, `status`, `questions` | `summary`, `history`) and reads the answers
 * back as frame actions (`answer`, `end`, `revisit`, `confirm`, `revise`), each carrying the `round`
 * it answers. The window draws that data natively (InterviewSurface.svelte) and must answer in the
 * exact shape `interview.html` does, so beaglectl cannot tell the two apart. This file is that shape.
 *
 * Each question kind is one entry in `KIND_LOGIC` (how a draft starts, when it counts as answered,
 * what the recommendation sets, what goes on the wire) plus one component in `kinds/index.ts`.
 */

export const INTERVIEW_APP = 'beagle-interview/1';

export interface InterviewOption {
  id: string;
  label: string;
  detail?: string;
  preview?: string;
  previewMarkdown?: string;
}

export interface InterviewBucket {
  id: string;
  label: string;
}

export interface InterviewQuestion {
  id: string;
  title: string;
  kind: string;
  body?: string;
  why?: string;
  placeholder?: string;
  multiline?: boolean;
  confidence?: 'high' | 'medium' | 'low';
  options: InterviewOption[];
  buckets: InterviewBucket[];
  recommended?: unknown;
  allowOther?: boolean;
  allowAdd?: boolean;
  required?: boolean;
  min?: number;
  max?: number;
  step?: number;
  value?: number;
  labels?: { min?: string; max?: string };
}

export interface HistoryEntry {
  round?: number;
  id: string;
  title: string;
  answer?: string;
  accepted?: boolean;
  note?: string;
}

export interface SummaryItem {
  id: string;
  text: string;
  provenance?: string;
}

export type InterviewStatus = 'asking' | 'summary' | 'thinking' | 'done' | '';

export interface InterviewData {
  title: string;
  intro: string;
  round: number;
  status: InterviewStatus;
  statusText: string;
  doneText: string;
  questions: InterviewQuestion[];
  summary: { markdown: string; items: SummaryItem[] } | null;
  history: HistoryEntry[];
}

export interface AddedItem {
  id: string;
  label: string;
}

/** What the user has done to one question so far. One loose shape for every kind. */
export interface Draft {
  delegated?: boolean;
  /** The user did something to this question (or took its recommendation). */
  touched?: boolean;
  note?: string;
  choice?: string;
  other?: string;
  choices?: string[];
  text?: string;
  value?: number;
  order?: string[];
  added?: AddedItem[];
  buckets?: Record<string, string[]>;
}

export interface KindLogic {
  init(q: InterviewQuestion): Draft;
  answered(q: InterviewQuestion, d: Draft): boolean;
  /** Sets the draft to the recommendation (only called when `hasRecommendation`). */
  recommend(q: InterviewQuestion, d: Draft): void;
  /** The kind's part of the answer, as beaglectl reads it. */
  collect(q: InterviewQuestion, d: Draft): Record<string, unknown>;
}

/** Items a user may add to a rank or buckets question; beaglectl takes no more. */
export const MAX_ADDED = 12;

const str = (v: unknown): string | undefined => (typeof v === 'string' ? v : undefined);
const num = (v: unknown): number | undefined => (typeof v === 'number' && Number.isFinite(v) ? v : undefined);
const trimmed = (s: string | undefined) => (s ?? '').trim();
const ids = (v: unknown): string[] => (Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : []);

function readOptions(v: unknown): InterviewOption[] {
  if (!Array.isArray(v)) return [];
  return v.flatMap((o): InterviewOption[] => {
    if (!o || typeof o !== 'object') return [];
    const r = o as Record<string, unknown>;
    if (typeof r.id !== 'string' || typeof r.label !== 'string') return [];
    return [{ id: r.id, label: r.label, detail: str(r.detail), preview: str(r.preview), previewMarkdown: str(r.previewMarkdown) }];
  });
}

function readBuckets(v: unknown): InterviewBucket[] {
  if (!Array.isArray(v)) return [];
  return v.flatMap((b): InterviewBucket[] => {
    if (!b || typeof b !== 'object') return [];
    const r = b as Record<string, unknown>;
    return typeof r.id === 'string' && typeof r.label === 'string' ? [{ id: r.id, label: r.label }] : [];
  });
}

function readQuestion(raw: unknown): InterviewQuestion | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  if (typeof r.id !== 'string' || typeof r.title !== 'string') return null;
  const labels = r.labels && typeof r.labels === 'object' ? (r.labels as Record<string, unknown>) : null;
  const confidence = r.confidence === 'high' || r.confidence === 'medium' || r.confidence === 'low' ? r.confidence : undefined;
  return {
    id: r.id,
    title: r.title,
    kind: typeof r.kind === 'string' ? r.kind : 'text',
    body: str(r.body),
    why: str(r.why),
    placeholder: str(r.placeholder),
    multiline: typeof r.multiline === 'boolean' ? r.multiline : undefined,
    confidence,
    options: readOptions(r.options),
    buckets: readBuckets(r.buckets),
    recommended: r.recommended ?? undefined,
    allowOther: typeof r.allowOther === 'boolean' ? r.allowOther : undefined,
    allowAdd: typeof r.allowAdd === 'boolean' ? r.allowAdd : undefined,
    required: typeof r.required === 'boolean' ? r.required : undefined,
    min: num(r.min),
    max: num(r.max),
    step: num(r.step),
    value: num(r.value),
    labels: labels ? { min: str(labels.min), max: str(labels.max) } : undefined
  };
}

/** The surface's data, made safe to draw. */
export function readInterview(data: Record<string, unknown>): InterviewData {
  const status = ['asking', 'summary', 'thinking', 'done'].includes(data.status as string) ? (data.status as InterviewStatus) : '';
  const s = data.summary && typeof data.summary === 'object' ? (data.summary as Record<string, unknown>) : null;
  const items: SummaryItem[] = s && Array.isArray(s.items)
    ? (s.items as unknown[]).flatMap((it): SummaryItem[] => {
        if (!it || typeof it !== 'object') return [];
        const r = it as Record<string, unknown>;
        return typeof r.id === 'string' && typeof r.text === 'string' ? [{ id: r.id, text: r.text, provenance: str(r.provenance) }] : [];
      })
    : [];
  const history: HistoryEntry[] = Array.isArray(data.history)
    ? (data.history as unknown[]).flatMap((h): HistoryEntry[] => {
        if (!h || typeof h !== 'object') return [];
        const r = h as Record<string, unknown>;
        if (typeof r.id !== 'string' || typeof r.title !== 'string') return [];
        return [{ round: num(r.round), id: r.id, title: r.title, answer: str(r.answer), accepted: r.accepted === true, note: str(r.note) }];
      })
    : [];
  return {
    title: str(data.title) ?? '',
    intro: str(data.intro) ?? '',
    round: num(data.round) ?? 0,
    status,
    statusText: str(data.statusText) ?? '',
    doneText: str(data.doneText) ?? '',
    questions: Array.isArray(data.questions)
      ? (data.questions as unknown[]).map(readQuestion).filter((q): q is InterviewQuestion => q !== null)
      : [],
    summary: s ? { markdown: str(s.markdown) ?? '', items } : null,
    history
  };
}

// ---- per kind ---------------------------------------------------------------------------------

const choiceLogic: KindLogic = {
  init: (q) => (q.kind === 'multi' ? { choices: [] } : {}),
  answered: (q, d) =>
    q.kind === 'multi'
      ? (d.choices?.length ?? 0) > 0 || !!trimmed(d.other)
      : d.choice !== undefined && (d.choice !== 'other' || !!trimmed(d.other)),
  recommend(q, d) {
    if (q.kind === 'multi') d.choices = ids(q.recommended);
    else if (typeof q.recommended === 'string') d.choice = q.recommended;
  },
  collect(q, d) {
    if (q.kind === 'multi') {
      const a: Record<string, unknown> = { choices: [...(d.choices ?? [])] };
      if (trimmed(d.other)) a.other = trimmed(d.other);
      return a;
    }
    const a: Record<string, unknown> = { choice: d.choice };
    if (d.choice === 'other') a.other = trimmed(d.other);
    return a;
  }
};

const textLogic: KindLogic = {
  init: () => ({}),
  answered: (_q, d) => !!trimmed(d.text),
  recommend(q, d) { if (typeof q.recommended === 'string') d.text = q.recommended; },
  collect: (_q, d) => ({ text: trimmed(d.text) })
};

const scaleLogic: KindLogic = {
  init: (q) => ({ value: q.value ?? num(q.recommended) ?? q.min ?? 0 }),
  answered: () => true,
  recommend(q, d) { if (typeof q.recommended === 'number') d.value = q.recommended; },
  collect: (_q, d) => ({ value: Number(d.value) })
};

const rankLogic: KindLogic = {
  init: (q) => ({ order: Array.isArray(q.recommended) ? ids(q.recommended) : q.options.map((o) => o.id), added: [] }),
  answered: () => true,
  recommend(q, d) { d.order = ids(q.recommended); d.added = []; },
  collect(_q, d) {
    const a: Record<string, unknown> = { order: [...(d.order ?? [])] };
    if (d.added?.length) a.added = d.added.map((x) => ({ ...x }));
    return a;
  }
};

/** pickorder: `order` is the chosen options, in the user's order; the rest are not chosen. */
const pickOrderLogic: KindLogic = {
  init: () => ({ order: [] }),
  answered: (q, d) => (d.order?.length ?? 0) >= (q.min ?? 1),
  recommend(q, d) { d.order = ids(q.recommended); },
  collect: (_q, d) => ({ order: [...(d.order ?? [])] })
};

/** buckets: `buckets` maps each column to its items in order; an item in none is unplaced. */
const bucketsLogic: KindLogic = {
  init: (q) => ({ buckets: Object.fromEntries(q.buckets.map((b) => [b.id, [] as string[]])), added: [] }),
  answered: (_q, d) => Object.values(d.buckets ?? {}).some((l) => l.length > 0),
  recommend(q, d) {
    const rec = q.recommended && typeof q.recommended === 'object' && !Array.isArray(q.recommended)
      ? (q.recommended as Record<string, unknown>) : {};
    d.buckets = Object.fromEntries(q.buckets.map((b) => [b.id, ids(rec[b.id])]));
    d.added = [];
  },
  collect(_q, d) {
    const a: Record<string, unknown> = { buckets: Object.fromEntries(Object.entries(d.buckets ?? {}).map(([k, v]) => [k, [...v]])) };
    if (d.added?.length) a.added = d.added.map((x) => ({ ...x }));
    return a;
  }
};

export const KIND_LOGIC: Record<string, KindLogic> = {
  choice: choiceLogic,
  multi: choiceLogic,
  confirm: choiceLogic,
  text: textLogic,
  scale: scaleLogic,
  rank: rankLogic,
  pickorder: pickOrderLogic,
  buckets: bucketsLogic
};

/** True when every question is a kind the window draws, so the native surface can stand in for the page. */
export function renderableNatively(data: Record<string, unknown>): boolean {
  if (data.app !== INTERVIEW_APP) return false;
  const qs = Array.isArray(data.questions) ? (data.questions as unknown[]) : [];
  return qs.every((q) => {
    const kind = q && typeof q === 'object' ? (q as { kind?: unknown }).kind : undefined;
    return kind === undefined || (typeof kind === 'string' && kind in KIND_LOGIC);
  });
}

export function hasRecommendation(q: InterviewQuestion): boolean {
  const r = q.recommended;
  if (r === undefined || r === null) return false;
  if (Array.isArray(r)) return r.length > 0;
  if (typeof r === 'object') return Object.values(r as Record<string, unknown>).some((v) => Array.isArray(v) && v.length > 0);
  return true;
}

export function isAnswered(q: InterviewQuestion, d: Draft): boolean {
  return !!d.delegated || (KIND_LOGIC[q.kind]?.answered(q, d) ?? false);
}

export function useRecommendation(q: InterviewQuestion, d: Draft): void {
  if (!hasRecommendation(q)) return;
  delete d.delegated;
  d.touched = true;
  KIND_LOGIC[q.kind]?.recommend(q, d);
}

/** The label an option, or an item the user added, goes by. */
export function itemLabel(q: InterviewQuestion, d: Draft, id: string): string {
  return q.options.find((o) => o.id === id)?.label ?? d.added?.find((x) => x.id === id)?.label ?? id;
}

/**
 * Adds the user's own item to a rank (at the bottom, `bucket` undefined) or a buckets question (into
 * `bucket`, or unplaced with null). Returns the new id, or null when the text is empty or the limit
 * is reached. Ids are `added-N`, the only ones beaglectl accepts as the user's.
 */
export function addItem(d: Draft, text: string, bucket?: string | null): string | null {
  const label = text.trim().slice(0, 200);
  const added = (d.added ??= []);
  if (!label || added.length >= MAX_ADDED) return null;
  let n = added.length + 1;
  while (added.some((x) => x.id === `added-${n}`)) n++;
  const id = `added-${n}`;
  added.push({ id, label });
  if (bucket === null) return id;
  if (bucket !== undefined) {
    const b = (d.buckets ??= {});
    (b[bucket] ??= []).push(id);
  } else {
    (d.order ??= []).push(id);
  }
  return id;
}

/** Removes an item the user added, wherever it was placed. */
export function removeAdded(d: Draft, id: string): void {
  d.added = (d.added ?? []).filter((x) => x.id !== id);
  if (d.order) d.order = d.order.filter((x) => x !== id);
  if (d.buckets) for (const k of Object.keys(d.buckets)) d.buckets[k] = d.buckets[k].filter((x) => x !== id);
}

/** Moves a buckets item into `bucket` at `index` (the end by default), or out of every bucket with null. */
export function placeItem(d: Draft, id: string, bucket: string | null, index?: number): void {
  const b = (d.buckets ??= {});
  for (const k of Object.keys(b)) b[k] = b[k].filter((x) => x !== id);
  if (bucket === null) return;
  const list = (b[bucket] ??= []);
  const at = index === undefined ? list.length : Math.max(0, Math.min(index, list.length));
  list.splice(at, 0, id);
}

/** A buckets question's items in no bucket yet: the agent's options, then the user's own. */
export function unplaced(q: InterviewQuestion, d: Draft): string[] {
  const placed = new Set(Object.values(d.buckets ?? {}).flat());
  return [...q.options.map((o) => o.id), ...(d.added ?? []).map((x) => x.id)].filter((x) => !placed.has(x));
}

/** choice, multi, confirm: presses option `id` (a second press on a choice clears it). */
export function pickOption(q: InterviewQuestion, d: Draft, id: string): void {
  delete d.delegated;
  if (q.kind === 'multi') {
    const l = d.choices ?? [];
    d.choices = l.includes(id) ? l.filter((x) => x !== id) : [...l, id];
  } else {
    d.choice = d.choice === id && q.kind !== 'confirm' ? undefined : id;
  }
}

/** pickorder: chooses or unchooses an option, keeping the chosen order. Respects `max`. */
export function togglePick(q: InterviewQuestion, d: Draft, id: string): void {
  const order = d.order ?? [];
  if (order.includes(id)) d.order = order.filter((x) => x !== id);
  else if (order.length < (q.max ?? q.options.length)) d.order = [...order, id];
}

// ---- time spent -------------------------------------------------------------------------------

/**
 * Active time per question, measured from the user's own activity: each interaction (a press, a
 * key, an edit) on a question is credited with the time since the previous interaction anywhere in
 * the round, capped at `IDLE_CAP_MS` — reading a question before touching it counts, a coffee break
 * does not. The first interaction is measured from when the round was shown.
 */
export const IDLE_CAP_MS = 45_000;

export interface Timing {
  shownAt: number;
  last: number | null;
  ms: Record<string, number>;
}

export function newTiming(now: number): Timing {
  return { shownAt: now, last: null, ms: {} };
}

export function recordActivity(t: Timing, questionId: string, now: number): void {
  const since = now - (t.last ?? t.shownAt);
  t.ms[questionId] = (t.ms[questionId] ?? 0) + Math.max(0, Math.min(since, IDLE_CAP_MS));
  t.last = now;
}

export function secondsOn(t: Timing | undefined, questionId: string): number {
  return Math.round((t?.ms[questionId] ?? 0) / 1000);
}

// ---- the answer -------------------------------------------------------------------------------

/**
 * The round's answers, keyed by question id, as `interview.html` sends them. With `partial`, a
 * question not answered yet goes as `{skipped: true}` (beaglectl asks it in a later round) rather
 * than as an empty answer. Every answer carries the active `seconds` spent on it.
 */
export function collectAnswers(
  questions: readonly InterviewQuestion[],
  drafts: Record<string, Draft>,
  timing: Timing | undefined,
  partial = false
): Record<string, Record<string, unknown>> {
  const out: Record<string, Record<string, unknown>> = {};
  for (const q of questions) {
    const d = drafts[q.id] ?? {};
    let a: Record<string, unknown>;
    if (d.delegated) a = { delegated: true };
    // A slider or a ranking always holds a value; untouched, it is still not the user's answer.
    else if (partial && (!isAnswered(q, d) || !d.touched)) a = { skipped: true };
    else a = KIND_LOGIC[q.kind]?.collect(q, d) ?? {};
    if (trimmed(d.note)) a.note = trimmed(d.note);
    a.seconds = secondsOn(timing, q.id);
    out[q.id] = a;
  }
  return out;
}

/** How many questions are answered, and whether every required one is. */
export function progress(questions: readonly InterviewQuestion[], drafts: Record<string, Draft>): {
  answered: number; /** answered by the user's own hand: what a partial send would send */ touched: number; total: number; complete: boolean;
} {
  let answered = 0;
  let touched = 0;
  let complete = true;
  for (const q of questions) {
    const d = drafts[q.id] ?? {};
    const ok = isAnswered(q, d);
    if (ok) answered++;
    else if (q.required !== false) complete = false;
    if (ok && (d.touched || d.delegated)) touched++;
  }
  return { answered, touched, total: questions.length, complete };
}

/** The summary's edits: each line the user changed, from what the agent wrote to what they wrote. */
export function summaryEdits(items: readonly SummaryItem[], drafts: Record<string, string>): Array<{ id: string; from: string; to: string }> {
  return items
    .filter((it) => drafts[it.id] !== undefined && drafts[it.id].trim() !== it.text)
    .map((it) => ({ id: it.id, from: it.text, to: drafts[it.id].trim() }));
}

export function logMarkdown(title: string, history: readonly HistoryEntry[]): string {
  return `# ${title || 'Interview'}\n\n` + history
    .map((e, i) => `${i + 1}. **${e.title}**: ${e.answer || '—'}${e.accepted ? ' (recommended)' : ''}${e.note ? `\n   ${e.note}` : ''}`)
    .join('\n') + '\n';
}

/** A fresh id for one press, as the page sends (`sid`). */
export function pressId(): string {
  const b = new Uint8Array(8);
  crypto.getRandomValues(b);
  return Array.from(b, (x) => x.toString(16).padStart(2, '0')).join('');
}
