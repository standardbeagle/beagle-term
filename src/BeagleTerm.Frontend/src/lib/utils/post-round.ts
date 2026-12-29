/**
 * A Program Question / Program Edit round as the daemon sends it on a post (`round`, docs/protocols/program-question.md
 * and program-edit.md). The daemon decides everything about it (validity, state, expiry); this only reads what it
 * says, keeps the user's draft, and shapes the answer the daemon checks.
 */

export type RoundProtocol = 'question' | 'edit' | 'offer';

export interface RoundOption {
  id: string;
  label: string;
  detail: string | null;
}

export interface RoundQuestion {
  id: string;
  kind: string;
  prompt: string | null;
  options: RoundOption[];
  recommended: string[];
  freeText: boolean;
  multiline: boolean;
  min: number;
  max: number;
  required: boolean;
  /** What the PROGRAM will use if the round expires: shown, never applied (option ids, or text). */
  default: string[] | string | null;
  scale: { min: number; max: number; step: number; minLabel: string | null; maxLabel: string | null } | null;
  /** Why it asks, or recommends what it does, in a line. Only a plan's questions say it. */
  why?: string;
}

export interface PostRound {
  protocol: RoundProtocol;
  id: string;
  state: string;
  /** The program's own name for itself: a CLAIM. The verified source is the post's terminal. */
  app: string | null;
  expiresAt: string | null;
  questions: RoundQuestion[];
  path: string | null;
  line: number | null;
  column: number | null;
  baseHash: string | null;
  withdrawReason: string | null;
  /** BeagleTerm asks it for the plan of a backlog item: no program waits for the answer. */
  forPlan?: true;
  /** An offer's view: `file`, or `diff` against `against`. */
  view: 'file' | 'diff';
  against: { path: string } | { git: string } | null;
}

/** Both sides of a diff offer as the daemon read them (`post:roundDiff`): left is the other side, right the file. */
export interface RoundDiff {
  path: string;
  left: { label: string; content: string | null };
  right: { label: string; content: string };
  line: number | null;
}

export function parseRoundDiff(raw: unknown): RoundDiff | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const side = (v: unknown): { label: string; content: string | null } | null => {
    if (!v || typeof v !== 'object') return null;
    const x = v as Record<string, unknown>;
    return typeof x.label === 'string' ? { label: x.label, content: str(x.content) } : null;
  };
  const left = side(r.left);
  const right = side(r.right);
  if (typeof r.path !== 'string' || !left || !right || right.content === null) return null;
  return { path: r.path, left, right: { label: right.label, content: right.content }, line: typeof r.line === 'number' ? r.line : null };
}

/** What a diff offer compares against, in words. */
export function againstLabel(round: PostRound): string | null {
  if (!round.against) return null;
  return 'git' in round.against ? `revision ${round.against.git}` : round.against.path;
}

/** The user's work on one question: the options picked (a rank's in order) and their words. */
export interface QuestionDraft {
  choices: string[];
  text: string;
}

const str = (v: unknown): string | null => (typeof v === 'string' ? v : null);
const num = (v: unknown, d: number): number => (typeof v === 'number' && Number.isFinite(v) ? v : d);

export function parseRound(raw: unknown): PostRound | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const protocol = r.protocol === 'question' || r.protocol === 'edit' || r.protocol === 'offer' ? r.protocol : null;
  if (!protocol || typeof r.id !== 'string') return null;
  const questions = Array.isArray(r.questions)
    ? (r.questions as unknown[]).flatMap((q): RoundQuestion[] => {
        if (!q || typeof q !== 'object') return [];
        const x = q as Record<string, unknown>;
        if (typeof x.id !== 'string' || typeof x.kind !== 'string') return [];
        const scale = x.scale && typeof x.scale === 'object' ? (x.scale as Record<string, unknown>) : null;
        const def = Array.isArray(x.default) ? (x.default as unknown[]).filter((d): d is string => typeof d === 'string') : str(x.default);
        return [{
          id: x.id,
          kind: x.kind,
          prompt: str(x.prompt),
          options: Array.isArray(x.options)
            ? (x.options as unknown[]).flatMap((o): RoundOption[] => {
                const y = (o && typeof o === 'object' ? o : {}) as Record<string, unknown>;
                return typeof y.id === 'string' && typeof y.label === 'string' ? [{ id: y.id, label: y.label, detail: str(y.detail) }] : [];
              })
            : [],
          recommended: Array.isArray(x.recommended) ? (x.recommended as unknown[]).filter((d): d is string => typeof d === 'string') : [],
          freeText: x.freeText === true,
          multiline: x.multiline === true,
          min: num(x.min, 0),
          max: num(x.max, 0),
          required: x.required !== false,
          default: def,
          scale: scale
            ? { min: num(scale.min, 0), max: num(scale.max, 10), step: num(scale.step, 1), minLabel: str(scale.minLabel), maxLabel: str(scale.maxLabel) }
            : null,
          ...(str(x.why) ? { why: str(x.why)! } : {})
        }];
      })
    : [];
  return {
    protocol,
    id: r.id,
    state: str(r.state) ?? 'open',
    app: str(r.app),
    ...(r.bind === 'item' ? { forPlan: true as const } : {}),
    expiresAt: str(r.expiresAt),
    questions,
    path: str(r.path),
    line: typeof r.line === 'number' ? r.line : null,
    column: typeof r.column === 'number' ? r.column : null,
    baseHash: str(r.baseHash),
    withdrawReason: str(r.withdrawReason),
    view: r.view === 'diff' ? 'diff' : 'file',
    against: parseAgainst(r.against)
  };
}

function parseAgainst(v: unknown): PostRound['against'] {
  if (!v || typeof v !== 'object') return null;
  const a = v as Record<string, unknown>;
  if (typeof a.path === 'string') return { path: a.path };
  if (typeof a.git === 'string') return { git: a.git };
  return null;
}

/**
 * A fresh draft for each question. The recommendation is NOT preselected: the spec forbids delivering what the user
 * did not choose, and a preselected option sent with one click is exactly that. A rank starts in the given order.
 */
export function initialDrafts(round: PostRound): Record<string, QuestionDraft> {
  const drafts: Record<string, QuestionDraft> = {};
  for (const q of round.questions)
    drafts[q.id] = { choices: q.kind === 'beagleterm.rank' ? q.options.map((o) => o.id) : [], text: '' };
  return drafts;
}

/** Whether the question has a place for text: words whose field an update took away could be neither seen nor removed. */
const takesText = (q: RoundQuestion): boolean => q.freeText || q.kind === 'text' || q.kind === 'beagleterm.scale';

/** A ranking nobody moved: the program's own order. For an optional question that is no answer of the user's. */
const unmovedRank = (q: RoundQuestion, d: QuestionDraft): boolean =>
  q.kind === 'beagleterm.rank' && q.options.every((o, i) => d.choices[i] === o.id);

/**
 * Keeps the user's in-progress work across an update of the round (same `key`): only for a question with the same id
 * and kind, and only options that still exist (spec, Updating a round).
 */
export function carryDrafts(prev: Record<string, QuestionDraft>, prevRound: PostRound | null, round: PostRound): Record<string, QuestionDraft> {
  const next = initialDrafts(round);
  if (!prevRound) return next;
  for (const q of round.questions) {
    const was = prevRound.questions.find((p) => p.id === q.id);
    const d = prev[q.id];
    if (!was || !d || was.kind !== q.kind) continue;
    const ids = new Set(q.options.map((o) => o.id));
    const kept = d.choices.filter((c) => ids.has(c));
    next[q.id] = {
      choices: q.kind === 'beagleterm.rank' && (kept.length !== q.options.length || unmovedRank(was, d)) ? next[q.id].choices : kept,
      text: takesText(q) ? d.text : ''
    };
  }
  return next;
}

/** A content fingerprint: an update the user must notice (arming restarts, the card says it changed). */
export const roundFingerprint = (post: { title: string | null; body: string | null }, round: PostRound): string =>
  JSON.stringify([post.title, post.body, round.expiresAt, round.questions]);

export function toggleChoice(q: RoundQuestion, d: QuestionDraft, id: string): QuestionDraft {
  if (q.kind === 'multi') {
    return { ...d, choices: d.choices.includes(id) ? d.choices.filter((c) => c !== id) : [...d.choices, id] };
  }
  // choice / confirm: one. What the user wrote stays: it goes with the option.
  return { choices: d.choices[0] === id ? [] : [id], text: d.text };
}

export function moveRank(d: QuestionDraft, from: number, to: number): QuestionDraft {
  if (to < 0 || to >= d.choices.length) return d;
  const choices = [...d.choices];
  const [x] = choices.splice(from, 1);
  choices.splice(to, 0, x);
  return { ...d, choices };
}

const answeredOne = (q: RoundQuestion, d: QuestionDraft | undefined): boolean =>
  !!d && (d.choices.length > 0 || d.text.trim().length > 0) && (q.kind !== 'multi' || (d.choices.length >= q.min && d.choices.length <= q.max) || (q.freeText && d.text.trim().length > 0 && d.choices.length === 0));

/** Every required question answered: the daemon still checks the whole answer. */
export const canSubmit = (round: PostRound, drafts: Record<string, QuestionDraft>): boolean =>
  round.questions.every((q) => !q.required || answeredOne(q, drafts[q.id]));

/** The answer the daemon checks: `{questionId: {choices, text}}`, skipped optional questions left out. */
export function collectRoundAnswers(round: PostRound, drafts: Record<string, QuestionDraft>): Record<string, { choices: string[]; text: string | null }> {
  const out: Record<string, { choices: string[]; text: string | null }> = {};
  for (const q of round.questions) {
    const d = drafts[q.id];
    if (!d) continue;
    const text = d.text.trim();
    if ((d.choices.length === 0 && !text) || (!q.required && unmovedRank(q, d))) continue;
    out[q.id] = { choices: d.choices, text: text || null };
  }
  return out;
}

/** "in 9 minutes" / "in 40 seconds": the countdown the expiry notice shows. Null once past or without expiry. */
export function expiresIn(expiresAt: string | null, now: number): string | null {
  if (!expiresAt) return null;
  const ms = Date.parse(expiresAt) - now;
  if (!(ms > 0)) return null;
  const s = Math.ceil(ms / 1000);
  if (s < 90) return `${s} second${s === 1 ? '' : 's'}`;
  const m = Math.round(s / 60);
  if (m < 90) return `${m} minute${m === 1 ? '' : 's'}`;
  const h = Math.round(m / 60);
  return `${h} hour${h === 1 ? '' : 's'}`;
}

/** What the program will use if the round expires, in the user's words (labels, not ids). */
export function defaultsText(round: PostRound): string | null {
  const parts = round.questions.flatMap((q) => {
    if (q.default === null || (Array.isArray(q.default) && q.default.length === 0)) return [];
    const said = Array.isArray(q.default) ? q.default.map((id) => q.options.find((o) => o.id === id)?.label ?? id).join(', ') : q.default;
    return [round.questions.length > 1 && q.prompt ? `${q.prompt}: ${said}` : said];
  });
  return parts.length ? parts.join('; ') : null;
}

/** How a round that takes no answer any more ended, in words; null while it is open. */
export function roundEnding(round: PostRound): string | null {
  const program = round.app ?? 'the program';
  if (round.forPlan && round.state === 'withdrawn') return 'The plan has changed or ended since, so this needs no answer any more.';
  switch (round.state) {
    case 'open': return null;
    case 'withdrawn': return `${program} withdrew this${round.withdrawReason ? `: ${round.withdrawReason}` : ''}.`;
    case 'expired': return `Expired before an answer${defaultsText(round) ? `; ${program} used its default` : ''}.`;
    case 'owner-gone': return `${program} ended before an answer, so nobody hears one now.`;
    default: return `${round.state.charAt(0).toUpperCase()}${round.state.slice(1)}.`;
  }
}

/** How long the Send button stays disarmed after a round appears or changes, so a stray keypress cannot answer it. */
export const ARMING_MS = 800;
