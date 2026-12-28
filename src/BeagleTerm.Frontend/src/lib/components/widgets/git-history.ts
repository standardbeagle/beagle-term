/**
 * The words and the layout of the before-and-after view (GitHistoryWidget): what a rebase would do,
 * worked out by the host (`git.history.preview`) without changing the repository.
 */
import { extractAnswer, extractQuestion, type Answer, type Question } from './history-answers';
import { leads, titleOf, type Chosen, type Plan, type Texts } from './history-edit';
import { commitOf, rowsInPieces, wholeRows, type ChangedFile, type Split } from './history-split';

export type RowOutcome = 'same' | 'replayed' | 'known' | 'already-there' | 'dropped' | 'empty' | 'conflict' | 'unknown';

export interface HistoryRow {
  hash: string;
  subject: string;
  /** Title and body. Null from a host that does not send it: messages cannot be changed there. */
  message: string | null;
  author: string;
  outcome: RowOutcome;
  conflictFiles: string[];
  /** What is open, with the texts; empty from a host that cannot take answers. */
  questions: Question[];
  /** The user's answers used in it. */
  answered: Answer[];
  branches: string[];
  onRemote: boolean;
}

export interface HistoryFile { status: string; path: string }

/** The steps of the edited plan so far; `at` of them are in use, the rest can be redone. */
export interface HistoryDraft { version: number; at: number; names: string[]; gone: number }

/** An Apply or a way back that was cut off while git changed files. `files` are the first few that are not as the branch has them. */
export interface Unfinished {
  branch: string; restorePoint: string; fileCount: number; files: string[];
  /** What to call the stash that puts everything aside, and its commit while it is there. */
  stashName: string; stash: string | null;
  /** Cut off between the branches of a stack: those left behind when this one moved, else those that moved alone. */
  stack: string[];
  branchMoved: boolean;
  /** The commit at the end of the branch that only holds changed files, when they were left there. */
  onTop: string | null;
}

/** Another branch on a commit that changes, and what becomes of it when it moves along. */
export interface StackBranch {
  name: string;
  from: string;
  /** The commit whose new version it goes to; null when nothing is left of its commits. */
  at: string | null;
  /** Open in another worktree: it stays. */
  elsewhere: boolean;
  /** Moves unless the user chooses otherwise. */
  moves: boolean;
  gains: number;
  loses: number;
}

/** A plan somebody else made for this branch, as it was worked out then. */
export interface Proposal {
  id: string;
  /** The terminal it came from; null when that is not known. */
  by: string | null;
  title: string;
  onto: string;
  commits: number;
  becomes: number;
  conflicts: boolean;
  /** Files that would end up different; null when a conflict leaves that open. */
  fileCount: number | null;
  answers: number;
  /** False once the branch or its new base moved. */
  current: boolean;
  /** This preview is the proposal's, to look at only. */
  shown: boolean;
  reasons: { hash: string; text: string }[];
}

/** The branch of the same name on a remote, as it was at the last fetch, when it differs from the one here. */
export interface RemoteCopy {
  name: string;
  remote: string;
  tip: string;
  adds: number;
  replaces: number;
  /** Of the replaced ones, those not known to have been in the branch here. */
  unseen: number;
  commits: { hash: string; subject: string; author: string; seen: boolean }[];
  isDefault: boolean;
  /** Shallow clone: there can be more commits than it can count. */
  isShallow: boolean;
}

/** `into`: the commit the draft puts it in. `problem`: why it cannot go into one. */
export interface OpenFile extends Partial<Chosen> { status: string; path: string; into: string | null; problem: string | null; /** `parts` are all it has. */ all?: boolean }

export interface HistoryPreview {
  refusal: string | null;
  branch: string | null;
  /** The commits this was worked out from. */
  head: string | null;
  ontoHash: string | null;
  canApply: boolean;
  /** The host can take commits apart. */
  canSplit: boolean;
  /** This host can put some of a file's changes into a commit. */
  canPutParts: boolean;
  /** The host can remember answers; `remembered` names the ones this result uses. */
  canRemember: boolean;
  remembered: string | null;
  unfinished: Unfinished | null;
  /** The other branches on commits that change; null while a conflict leaves it open, or from an older host. */
  stack: StackBranch[] | null;
  onto: string | null;
  newOnBase: number;
  commitCount: number;
  mergeCount: number;
  /** Oldest first, as the host replays them. */
  rows: HistoryRow[];
  /** Null while a conflict leaves the final files open. */
  files: HistoryFile[] | null;
  fileCount: number;
  changedFiles: number;
  untrackedFiles: number;
  /** What is not committed; empty from an older host. `uncommitted` names the texts of those this result uses. */
  openFiles: OpenFile[];
  uncommitted: string | null;
  /** Where the branch leaves its base: with that as the base, the branch stays where it is. */
  mergeBase: string | null;
  plan: Plan;
  /** Null from a host that cannot keep an edited plan: the view is then read-only. */
  draft: HistoryDraft | null;
  proposal: Proposal | null;
  remoteCopy: RemoteCopy | null;
  /** The commits the branch would have, oldest first: the files of each, by git's name, and what it is made of. Null while that is open. */
  resultCommits: { tree: string; from: string[] }[] | null;
  /** The host can run a command on each of them. */
  canTest: boolean;
}

const OUTCOMES: readonly string[] = ['same', 'replayed', 'known', 'already-there', 'dropped', 'empty', 'conflict', 'unknown'];
export const str = (v: unknown): string => (typeof v === 'string' ? v : '');
const num = (v: unknown): number => (typeof v === 'number' && Number.isFinite(v) ? v : 0);
const strings = (v: unknown): string[] => (Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : []);
const records = (v: unknown): Record<string, unknown>[] =>
  Array.isArray(v) ? v.filter((x): x is Record<string, unknown> => !!x && typeof x === 'object') : [];

/** The base this panel was asked for; null = the host picks. */
export function requestedOnto(data: Record<string, unknown>): string | null {
  return str(data.requestedOnto) || null;
}

const answers = (v: unknown): Answer[] => records(v).map(extractAnswer).filter((a) => a !== null);

function extractUnfinished(value: unknown): Unfinished | null {
  const [u] = records([value]);
  if (!u || !str(u.branch)) return null;
  return { branch: str(u.branch), restorePoint: str(u.restorePoint), fileCount: num(u.fileCount), files: strings(u.files), stashName: str(u.stashName), stash: str(u.stash) || null,
    stack: strings(u.stack), branchMoved: u.branchMoved === true, onTop: str(u.onTop) || null };
}

function extractProposal(value: unknown): Proposal | null {
  const [offer] = records([value]);
  const [s] = records([offer?.summary]);
  if (!s || !str(s.id)) return null;
  return {
    id: str(s.id), by: str(s.by) || null, title: str(s.title), onto: str(s.onto), commits: num(s.commits), becomes: num(s.becomes),
    conflicts: s.conflicts === true, fileCount: typeof s.fileCount === 'number' ? s.fileCount : null, answers: num(s.answers),
    current: offer.current === true, shown: offer.shown === true,
    reasons: records(offer.reasons).map((r) => ({ hash: str(r.hash), text: str(r.text) })),
  };
}

/** What a proposal comes to, in one line, with its base when that is not the one of the preview on screen. */
export function proposalText(p: Proposal, preview: HistoryPreview): string {
  const base = p.onto === preview.onto ? '' : ` on ${baseName({ ...preview, onto: p.onto })}`;
  const files = p.conflicts ? 'It stops at a conflict.'
    : p.fileCount === null ? '' : `Final files: ${p.fileCount === 0 ? 'the same' : `${count(p.fileCount, 'file')} different`}.`;
  const becomes = p.becomes === p.commits ? `${count(p.commits, 'commit')}, changed` : `${count(p.commits, 'commit becomes', 'commits become')} ${p.becomes || 'none'}`;
  return [`${becomes}${base}.`, files, p.answers ? `${count(p.answers, 'conflict')} answered.` : ''].filter(Boolean).join(' ');
}

/** The reply as the view reads it, or null before the first one arrived. */
export function extractHistory(data: Record<string, unknown>): HistoryPreview | null {
  if (!Array.isArray(data.rows) && !data.refusal) return null;
  const rows = records(data.rows);
  const steps = Array.isArray(data.steps) ? data.steps.map(strings).filter((s) => s.length) : rows.map((r) => [str(r.hash)]);
  const kept = new Set(steps.flat());
  const openFiles = records(data.openFiles).filter((f) => str(f.path))
    .map((f) => ({ status: str(f.status), path: str(f.path), into: str(f.into) || null, problem: str(f.problem) || null, ...choiceOf(f), all: f.all === true }));
  const splits = extractSplits(data.splits);
  const uncommitted = openFiles.flatMap((f) => (f.into ? [{ path: f.path, into: f.into, ...choiceOf(f) }] : []));
  return {
    mergeBase: str(data.mergeBase) || null,
    plan: {
      steps,
      dropped: rows.map((r) => str(r.hash)).filter((h) => !kept.has(h)),
      messages: Object.fromEntries(records(data.messages).map((m) => [str(m.hash), str(m.text)]).filter(([hash, text]) => hash && text)),
      // Kept from a newer session server; this one would refuse every edit that has it.
      answers: answers(data.answers).filter((a) => a.take !== 'ask' || data.canRemember === true),
      ...(uncommitted.length ? { uncommitted } : {}),
      ...(splits.length ? { splits } : {}),
    },
    draft: extractDraft(data.draft),
    proposal: extractProposal(data.proposal),
    remoteCopy: extractCopy(data.remoteCopy, str(data.branch)),
    resultCommits: Array.isArray(data.resultCommits) ? records(data.resultCommits).map((c) => ({ tree: str(c.tree), from: strings(c.from) })) : null,
    canTest: data.canTest === true,
    refusal: str(data.refusal) || null,
    branch: str(data.branch) || null,
    head: str(data.head) || null,
    ontoHash: str(data.ontoHash) || null,
    canApply: data.canApply === true,
    canSplit: data.canSplit === true,
    canPutParts: data.canPutParts === true,
    canRemember: data.canRemember === true,
    remembered: str(data.remembered) || null,
    unfinished: extractUnfinished(data.unfinished),
    stack: Array.isArray(data.stack) ? records(data.stack).filter((b) => str(b.name) && str(b.from)).map((b) => ({
      name: str(b.name), from: str(b.from), at: str(b.at) || null, elsewhere: b.elsewhere === true, moves: b.moves === true,
      gains: num(b.gains), loses: num(b.loses),
    })) : null,
    onto: str(data.onto) || null,
    newOnBase: num(data.newOnBase),
    commitCount: num(data.commitCount),
    mergeCount: num(data.mergeCount),
    rows: rows.map((r) => ({
      hash: str(r.hash),
      subject: str(r.subject),
      message: typeof r.message === 'string' ? r.message : null,
      author: str(r.author),
      // An outcome this window does not know is never shown as a clean one.
      outcome: (OUTCOMES.includes(str(r.outcome)) ? r.outcome : 'unknown') as RowOutcome,
      conflictFiles: strings(r.conflictFiles),
      questions: records(r.questions).map(extractQuestion),
      answered: answers(r.answered),
      branches: strings(r.branches),
      onRemote: r.onRemote === true,
    })),
    files: Array.isArray(data.files) ? records(data.files).map((f) => ({ status: str(f.status), path: str(f.path) })) : null,
    fileCount: num(data.fileCount),
    changedFiles: num(data.changedFiles),
    untrackedFiles: num(data.untrackedFiles),
    openFiles,
    uncommitted: str(data.uncommitted) || null,
  };
}

const choiceOf = (f: { parts?: unknown; diff?: unknown }): Chosen | null =>
  (Array.isArray(f.parts) && str(f.diff) ? { parts: f.parts.map(num), diff: str(f.diff) } : null);

function extractSplits(value: unknown): Split[] {
  return records(value).filter((s) => str(s.hash) && Array.isArray(s.pieces)).map((s) => ({
    hash: str(s.hash),
    pieces: (s.pieces as unknown[]).map((piece) => records(piece).map((c) => ({
      path: str(c.path), ...(Array.isArray(c.parts) ? { parts: c.parts.map(num) } : {}),
    }))),
  }));
}

/** What a commit changes, or null when the host cannot list it. */
export function extractChanges(value: Record<string, unknown>): ChangedFile[] | null {
  if (str(value.refusal) || !Array.isArray(value.files)) return null;
  return records(value.files).map((f) => ({
    path: str(f.path), status: str(f.status), binary: f.binary === true,
    parts: records(f.parts).map((p) => ({ line: num(p.line), removed: num(p.removed), added: num(p.added), text: typeof p.text === 'string' ? p.text : null })),
  }));
}

/** The preview with a row for every piece of `plan`, also while the host has not answered for it yet. */
export const inPieces = (p: HistoryPreview | null, plan: Plan): HistoryPreview | null =>
  (p && plan !== p.plan ? { ...p, rows: rowsInPieces(p.rows, plan.splits) } : p);

function extractCopy(value: unknown, branch: string): RemoteCopy | null {
  if (!value || typeof value !== 'object') return null;
  const c = value as Record<string, unknown>;
  const name = str(c.name);
  if (!branch || !name.endsWith(`/${branch}`) || !str(c.tip)) return null;
  return {
    name, remote: name.slice(0, -branch.length - 1), tip: str(c.tip), adds: num(c.adds), replaces: num(c.replaces), unseen: num(c.unseen),
    commits: records(c.commits).map((r) => ({ hash: str(r.hash), subject: str(r.subject), author: str(r.author), seen: r.seen === true })),
    isDefault: c.isDefault === true, isShallow: c.isShallow === true,
  };
}

export function extractDraft(value: unknown): HistoryDraft | null {
  if (!value || typeof value !== 'object') return null;
  const d = value as Record<string, unknown>;
  return { version: num(d.version), at: num(d.at), names: strings(d.versions), gone: num(d.gone) };
}

export const count = (n: number, one: string, many = `${one}s`): string => `${n} ${n === 1 ? one : many}`;

export function refusalText(p: HistoryPreview): string {
  const base = baseName(p);
  switch (p.refusal) {
    case 'git-too-old': return 'This needs git 2.38 or newer on this host.';
    case 'no-commits': return 'This repository has no commits yet.';
    case 'unknown-base': return p.onto
      ? `There is no branch, tag or commit called ${p.onto}.`
      : 'No main branch was found. Choose where to put your commits.';
    case 'nothing-in-common': return `Your branch and ${base} have no commit in common.`;
    case 'in-progress': return 'A merge, rebase, cherry-pick or revert is in progress. Finish or abort it first.';
    case 'merge-commits': return `Your branch has ${count(p.mergeCount, 'merge commit')} that ${base} does not have. `
      + 'This view cannot show the result for merge commits yet.';
    case 'too-long': return `${p.commitCount} commits are too many for this view.`;
    case 'cannot-split': return 'A commit of your draft cannot be split like this, or its changes are too large. Press Undo until the split is gone.';
    default: return 'git could not work out the result.';
  }
}

export type CellTone = 'plain' | 'good' | 'warn';
export interface Cell { id: string; label: string; value: string; tone: CellTone }

/** The base is where the branch started, so its commits are edited where they are. */
export const inPlace = (p: HistoryPreview): boolean => p.onto !== null && p.onto === p.mergeBase;

export function baseName(p: HistoryPreview): string {
  if (!p.onto) return 'the new base';
  if (inPlace(p)) return 'where it started';
  return /^[0-9a-f]{40,64}$/.test(p.onto) ? p.onto.slice(0, 7) : p.onto;
}

/** There is something to show beside the branch as it is, or something to edit. */
export const hasColumns = (p: HistoryPreview): boolean => p.commitCount > 0 && (p.newOnBase > 0 || p.draft !== null || p.proposal?.shown === true);

export function title(p: HistoryPreview, plan: Plan = p.plan): string {
  const base = baseName(p);
  if (p.commitCount === 0) return `Everything on your branch is already in ${base}`;
  const where = p.newOnBase === 0 ? '' : ` on top of ${base}`;
  const written = plan.steps.filter((s) => s[0] in plan.messages).length;
  const words = written ? `, ${written} with a new message` : '';
  if (!sameOrder(p, plan)) {
    const after = resultRows(p, plan).length;
    if (after === p.commitCount) return `${count(after, 'commit')} ${!plan.splits?.length ? 'in a new order' : plan.dropped.length || p.rows.some((r) => r.outcome === 'already-there' || r.outcome === 'empty') ? 'with some changes left out' : 'with changes moved between them'}${where}${words}`;
    return `${count(p.commitCount, 'commit becomes', 'commits become')} ${after || 'none'}${after ? where + words : ''}`;
  }
  if (inPlace(p)) return `${count(p.commitCount, 'commit')}, on the base they have now${words}`;
  if (p.newOnBase === 0) return words ? `${count(p.commitCount, 'commit')}${words}` : `Your branch is already on the latest ${base}`;
  const stays = new Set(p.rows.filter((r) => r.outcome !== 'already-there').map((r) => commitOf(r.hash)));
  const left = wholeRows(p.rows).filter((r) => !stays.has(r.hash)).length;
  const moved = `${count(p.commitCount - left, 'commit')}${where}`;
  return `${moved}${left ? `, ${left} left out` : ''}${words}`;
}

/** Every commit is its own and in its place; the messages can still differ. */
const sameOrder = (p: HistoryPreview, plan: Plan): boolean => {
  // The pieces of a commit that are together again are that commit.
  const rows = wholeRows(p.rows);
  return !plan.dropped.length && plan.steps.length === rows.length && plan.steps.every((s, i) => s.every((h) => commitOf(h) === rows[i].hash));
};

/** What the commits are called with this plan. */
export function textsOf(p: HistoryPreview | null, plan: Plan): Texts {
  // A proposal names whole commits, also one that the draft has in pieces.
  const row = (hash: string) => p?.rows.find((r) => r.hash === hash) ?? p?.rows.find((r) => commitOf(r.hash) === hash);
  return {
    subject: (hash) => (hash in plan.messages ? titleOf(plan.messages[hash]) : row(hash)?.subject ?? ''),
    message: (hash) => plan.messages[hash] ?? row(hash)?.message ?? null,
  };
}

/** One cell per fact. Only the facts that are true get one. */
export function barCells(p: HistoryPreview): Cell[] {
  const cells: Cell[] = [];
  const conflicts = resultRows(p).filter((r) => r.outcome === 'conflict').length;
  // What comes after a conflict can depend on the answer, and then may ask something of its own.
  const later = p.rows.some((r) => r.outcome === 'unknown');
  cells.push(conflicts
    ? { id: 'conflicts', label: 'Conflicts', value: later ? `At least ${conflicts}` : `${conflicts}`, tone: 'warn' }
    : { id: 'conflicts', label: 'Conflicts', value: 'None', tone: 'good' });
  const before = p.rows.flatMap((r) => r.answered).filter((a) => a.rememberedAt).length;
  if (before) cells.push({ id: 'remembered', label: 'Answered as before', value: `${before}`, tone: 'plain' });
  cells.push({
    id: 'files', label: 'Final files', tone: 'plain',
    value: p.files === null ? 'Known after the conflict' : p.fileCount === 0 ? (conflicts ? 'The same as now, whatever the answer' : 'The same as now') : `${count(p.fileCount, 'file')} changed`,
  });
  const open = p.changedFiles + p.untrackedFiles;
  if (open) cells.push({ id: 'uncommitted', label: 'Not committed', value: count(open, 'file'), tone: 'plain' });
  const others = [...new Set(p.rows.filter((r) => r.outcome !== 'same').flatMap((r) => r.branches))];
  // With a draft they are listed beside Apply, each with what becomes of it.
  if (others.length && (p.stack === null || !p.draft)) cells.push({ id: 'branches', label: 'Also on these commits', value: others.join(', '), tone: 'plain' });
  const pushed = new Set(p.rows.filter((r) => r.onRemote && r.outcome !== 'same').map((r) => commitOf(r.hash))).size;
  if (pushed) cells.push({ id: 'pushed', label: 'Already pushed', value: `${count(pushed, 'commit')}. The next push has to replace ${pushed === 1 ? 'it' : 'them'} there`, tone: 'warn' });
  return cells;
}

/** Row height and gap in px: the joining lines are drawn from these, so the rows must keep them. */
export const ROW = 48;
export const GAP = 6;

/** `updating`: the host has not answered for the latest edit yet. */
export type ResultOutcome = RowOutcome | 'updating';

/** A commit as it would be: the first of its sources gives it its message. */
export interface ResultRow { hash: string; subject: string; reworded: boolean; sources: HistoryRow[]; outcome: ResultOutcome; conflictFiles: string[] }

export interface Join { hash: string; from: number; to: number; outcome: ResultOutcome }

/** The worst one speaks for the whole commit. */
const WORST: readonly RowOutcome[] = ['conflict', 'unknown', 'known', 'replayed', 'same', 'empty', 'already-there', 'dropped'];

/** Oldest first. A plan the preview does not answer for yet has every commit `updating`. */
export function resultRows(p: HistoryPreview, plan: Plan = p.plan): ResultRow[] {
  const byHash = new Map(p.rows.map((r) => [r.hash, r]));
  const texts = textsOf(p, plan);
  return plan.steps
    .map((step) => {
      const sources = step.map((h) => byHash.get(h)).filter((r) => r !== undefined);
      return {
        hash: sources[0]?.hash ?? '', subject: sources[0] ? texts.subject(sources[0].hash) : '', sources,
        reworded: !!sources[0] && leads(plan, sources[0].hash) && sources[0].hash in plan.messages,
        outcome: plan === p.plan ? WORST.find((o) => sources.some((r) => r.outcome === o)) ?? 'unknown' : 'updating' as const,
        conflictFiles: sources.flatMap((r) => r.conflictFiles),
      };
    })
    .filter((r) => r.sources.length && r.outcome !== 'already-there' && r.outcome !== 'empty');
}

/** Both columns newest first, and which row on the left becomes which on the right. */
export function layout(p: HistoryPreview, plan: Plan = p.plan): Columns {
  const before = [...p.rows].reverse();
  const after = resultRows(p, plan).reverse();
  const joins = after.flatMap((r, to) =>
    r.sources.map((source) => ({ hash: source.hash, from: before.indexOf(source), to, outcome: r.outcome })));
  return { before, after, joins };
}

export interface Columns { before: HistoryRow[]; after: ResultRow[]; joins: Join[] }

/** Every commit is still its own and in its place, under its own title: beside it the branch as it is now says nothing. */
export function isSameList({ before, after }: Columns): boolean {
  return before.length === after.length && after.every((r, i) => r.sources.length === 1 && !r.reworded && r.sources[0].hash === before[i].hash);
}

/** The branch without any change, in the same shape, to look at in place of the result. */
export function asItIs(p: HistoryPreview): Columns {
  p = { ...p, rows: wholeRows(p.rows) };
  const { before, after, joins } = layout(p, { steps: p.rows.map((r) => [r.hash]), dropped: [], messages: {} });
  return { before, after: after.map((r) => ({ ...r, outcome: 'same' })), joins: joins.map((j) => ({ ...j, outcome: 'same' })) };
}

/** Commits nothing was done to, shown as one line on both sides. Newest first, and `hash` is the newest one. */
export interface Run { hash: string; hashes: string[]; newest: string; oldest: string; outcome: ResultOutcome }
export const isRun = (item: object): item is Run => 'hashes' in item;

/** The commits people tidy up are the newest, so those are always in view. */
const ALWAYS_SHOWN = 8;
const LONGEST_SHOWN = 8;

/** Long runs of untouched commits as one line each. `stays` names the commits that keep a line of their own. */
export function foldRuns(columns: Columns, stays: (hash: string) => boolean): { before: (HistoryRow | Run)[]; after: (ResultRow | Run)[]; joins: Join[] } {
  const place = new Map(columns.before.map((r, i) => [r.hash, i]));
  const untouched = (r: ResultRow): boolean =>
    r.sources.length === 1 && !r.reworded && !r.sources[0].branches.length && !r.sources[0].answered.length && r.outcome !== 'conflict'
    && place.get(r.hash)! >= ALWAYS_SHOWN && !stays(r.hash);
  const found: ResultRow[][] = [];
  let last: ResultRow | null = null;
  for (const row of columns.after) {
    if (!untouched(row)) { last = null; continue; }
    // Next to each other on both sides, or the line would hide a move.
    if (last && place.get(row.hash) === place.get(last.hash)! + 1) found.at(-1)!.push(row);
    else found.push([row]);
    last = row;
  }
  const runs = new Map<string, Run>();
  for (const rows of found) {
    if (rows.length <= LONGEST_SHOWN) continue;
    const has = (o: ResultOutcome) => rows.some((r) => r.outcome === o);
    const run: Run = {
      hash: rows[0].hash, hashes: rows.map((r) => r.hash), newest: rows[0].subject, oldest: rows.at(-1)!.subject,
      outcome: has('updating') ? 'updating' : has('unknown') ? 'unknown' : has('known') ? 'known' : has('replayed') ? 'replayed' : 'same',
    };
    for (const hash of run.hashes) runs.set(hash, run);
  }
  const fold = <T extends { hash: string }>(rows: T[]): (T | Run)[] =>
    rows.flatMap((r): (T | Run)[] => {
      const run = runs.get(r.hash);
      return !run ? [r] : run.hash === r.hash ? [run] : [];
    });
  const before = fold(columns.before);
  const after = fold(columns.after);
  const left = new Map(before.map((r, i) => [r.hash, i]));
  const right = new Map(after.map((r, i) => [r.hash, i]));
  const joins = columns.joins
    .filter((j) => (runs.get(j.hash)?.hash ?? j.hash) === j.hash)
    .map((j) => ({ ...j, outcome: runs.get(j.hash)?.outcome ?? j.outcome, from: left.get(j.hash)!, to: right.get(columns.after[j.to].hash)! }));
  return { before, after, joins };
}

/** The commits with this in their message, or a hash that starts with it; newest first. */
export function findCommits(p: HistoryPreview, texts: Texts, query: string): string[] {
  const wanted = query.trim().toLowerCase();
  if (!wanted) return [];
  return p.rows
    .filter((r) => r.hash.startsWith(wanted) || `${texts.subject(r.hash)}\n${texts.message(r.hash) ?? ''}`.toLowerCase().includes(wanted))
    .map((r) => r.hash)
    .reverse();
}

export const rowMiddle = (index: number): number => index * (ROW + GAP) + ROW / 2;

/** For a commit that an answer took everything from: it is not on the base, the answer leaves it out. */
const leftOut = (whose: string): string => `nothing left of it after ${whose} answer, left out`;
export const whoseAnswers = (p: HistoryPreview | null): string => (p?.proposal?.shown ? 'its' : 'your');

export function outcomeText(r: { outcome: ResultOutcome; conflictFiles: string[]; sources?: HistoryRow[]; answered?: Answer[] }, base: string, whose = 'your'): string {
  switch (r.outcome) {
    case 'same': return 'not changed';
    case 'replayed': {
      const used = (r.sources ?? [r]).flatMap((s) => s.answered ?? []);
      if (!used.length) return 'no conflict';
      return used.every((a) => a.rememberedAt) ? 'answered as before' : `with ${whose} answer`;
    }
    case 'known': return 'no question: files as in your history now';
    case 'already-there': return r.answered?.length ? leftOut(whose) : `already in ${base}, left out`;
    case 'dropped': return 'dropped';
    case 'empty': return r.answered?.length ? leftOut(whose) : 'nothing left of it, so no commit';
    case 'conflict': return r.conflictFiles.length === 1 ? `Conflict in ${r.conflictFiles[0]}` : `Conflict in ${r.conflictFiles.length} files`;
    case 'unknown': return 'depends on the conflict';
    case 'updating': return 'working it out…';
  }
}

/** What happened to a commit of the branch, for the ones that are not simply there afterwards. */
export function fateText(p: HistoryPreview, plan: Plan, row: HistoryRow): string | null {
  if (plan.dropped.includes(row.hash)) return 'dropped';
  const lead = plan.steps.find((s) => s.includes(row.hash))?.[0];
  if (lead !== undefined && lead !== row.hash) return `folded into ${textsOf(p, plan).subject(lead) || 'another commit'}`;
  return plan === p.plan && (row.outcome === 'already-there' || row.outcome === 'empty') ? outcomeText(row, baseName(p), whoseAnswers(p)) : null;
}

const FILE_STATUS: Record<string, string> = { A: 'added', D: 'removed', M: 'changed', T: 'changed' };
export const fileStatus = (s: string): string => FILE_STATUS[s.charAt(0)] ?? 'changed';
