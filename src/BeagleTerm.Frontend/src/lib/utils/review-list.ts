/**
 * Review panels (docs/features/surfaces.md § Reviews): a surface its emitter is waiting on the user
 * to answer. The DAEMON decides every fact here — that a surface is a review (its emitter waited on
 * it), when it started asking, which project it belongs to (its terminal's directory and repository
 * then), and what became of it (submitted, dismissed, withdrawn). This module only reads those
 * facts off the wire and arranges them: pending reviews and the archive, grouped by project.
 */
import { projectKeyOf, projectNameOf } from './rail-projects';
import type { RepoIdentity } from '$lib/types';
import type { Surface } from '$lib/stores/surfaces.svelte';

export type ReviewOutcome = 'submitted' | 'dismissed' | 'withdrawn';

/** One closed review, as the daemon archived it. `data` is present only once fetched whole. */
export interface ArchivedReview {
  archiveId: string;
  /** The surface's own id, and the terminal that asked. */
  id: string;
  ownerProcessId: string;
  emitterName: string | null;
  kind: string;
  title: string | null;
  outcome: ReviewOutcome;
  actionId: string | null;
  actionLabel: string | null;
  values: Record<string, unknown> | null;
  data?: Record<string, unknown>;
  cwd: string | null;
  repo: RepoIdentity | null;
  askedAt: string;
  closedAt: string;
  /** False when the daemon could not write it to disk: it is held in memory only. */
  saved: boolean;
  /** The host it came from (the session manager this window reached it through). */
  sessionManagerId: string;
}

const OUTCOMES = new Set<ReviewOutcome>(['submitted', 'dismissed', 'withdrawn']);

const str = (v: unknown): string | null => (typeof v === 'string' ? v : null);
const obj = (v: unknown): Record<string, unknown> | null =>
  v && typeof v === 'object' && !Array.isArray(v) ? (v as Record<string, unknown>) : null;

/** A wire archive entry made safe to hold, or null when it is not one. */
export function parseArchived(raw: unknown, sessionManagerId: string): ArchivedReview | null {
  const r = obj(raw);
  if (!r || typeof r.archiveId !== 'string' || typeof r.id !== 'string' || typeof r.ownerProcessId !== 'string') return null;
  if (!OUTCOMES.has(r.outcome as ReviewOutcome)) return null;
  if (typeof r.askedAt !== 'string' || typeof r.closedAt !== 'string') return null;
  const emitter = obj(r.emitter);
  const data = obj(r.data);
  const repo = obj(r.repo);
  return {
    archiveId: r.archiveId,
    id: r.id,
    ownerProcessId: r.ownerProcessId,
    emitterName: str(emitter?.name),
    kind: str(r.kind) ?? 'markdown',
    title: str(r.title),
    outcome: r.outcome as ReviewOutcome,
    actionId: str(r.actionId),
    actionLabel: str(r.actionLabel),
    values: obj(r.values),
    ...(data ? { data } : {}),
    cwd: str(r.cwd),
    repo: repo && typeof repo.state === 'string' ? (repo as unknown as RepoIdentity) : null,
    askedAt: r.askedAt,
    closedAt: r.closedAt,
    saved: r.saved !== false,
    sessionManagerId
  };
}

/** A surface waiting on the user, with where it is filed. */
export interface PendingReview {
  surface: Surface;
  since: string;
  cwd: string | null;
  repo: RepoIdentity | null;
}

/**
 * An interview its agent has finished (`interview_done`): nothing in it waits on the user any more,
 * whatever review mark it still carries — the daemon keeps a pending mark across the emitter's
 * redraws, and the closing redraw is one of them.
 */
function finishedInterview(s: Surface): boolean {
  return s.kind === 'frame' && s.data?.app === 'beagle-interview/1' && s.data?.status === 'done';
}

/**
 * Every surface the daemon marked pending, oldest ask first. An ended terminal's are not waiting, and
 * neither is a finished interview.
 */
export function pendingOf(all: readonly Surface[]): PendingReview[] {
  return all
    .filter((s) => s.review?.state === 'pending' && s.state !== 'closed' && !finishedInterview(s))
    .map((s) => ({ surface: s, since: s.review!.since, cwd: s.review!.cwd ?? null, repo: s.review!.repo ?? null }))
    .sort((a, b) => a.since.localeCompare(b.since));
}

/** Where a review is listed: its project (the rail's own key), else the folder it was asked from. */
export interface ReviewGroup {
  key: string;
  name: string;
  /** The directory, for a review that was not asked from inside a repository. */
  path: string | null;
  pending: PendingReview[];
  archived: ArchivedReview[];
}

export const NO_PROJECT = 'none:';

function basename(path: string): string {
  const parts = path.split(/[\\/]/).filter(Boolean);
  return parts[parts.length - 1] ?? path;
}

/**
 * A Windows path names one folder however it is cased (C:\WINDOWS\… and C:\Windows\… are the same
 * directory, and a service account's profile is spelled both ways), so it is keyed case-folded and
 * without a trailing separator. A POSIX path is case-sensitive and kept as it is.
 */
function folderKey(cwd: string): string {
  return /^[A-Za-z]:[\\/]/.test(cwd) || cwd.startsWith('\\\\')
    ? cwd.replace(/[\\/]+$/, '').replace(/\//g, '\\').toLowerCase()
    : cwd;
}

function groupOf(repo: RepoIdentity | null, cwd: string | null, hostKey: string | null): { key: string; name: string; path: string | null } {
  const key = projectKeyOf(repo ?? undefined, hostKey);
  if (key && repo) return { key, name: projectNameOf(repo), path: null };
  if (cwd) return { key: `folder:${hostKey ?? 'local'}|${folderKey(cwd)}`, name: basename(cwd), path: cwd };
  return { key: NO_PROJECT, name: 'No project', path: null };
}

/** The name a review is filed under: its project, else its folder; null when nothing is known. */
export function reviewPlaceName(repo: RepoIdentity | null | undefined, cwd: string | null | undefined): string | null {
  if (repo?.state === 'repo' && (repo.originUrl || repo.mainRoot || repo.root)) return projectNameOf(repo);
  return cwd ? basename(cwd) : null;
}

/**
 * Pending and archived reviews grouped by project, keyed exactly as the Projects lens keys its
 * projects (`projectKeyOf`), so a group lines up with the project it belongs to. Groups with
 * something pending come first, then by the newest activity; archives newest first.
 */
export function groupReviews(pending: readonly PendingReview[], archived: readonly ArchivedReview[],
  hostKeyOf: (sessionManagerId: string) => string | null): ReviewGroup[] {
  const groups = new Map<string, ReviewGroup>();
  const at = (g: { key: string; name: string; path: string | null }) => {
    let group = groups.get(g.key);
    if (!group) groups.set(g.key, (group = { ...g, pending: [], archived: [] }));
    return group;
  };
  for (const p of pending) at(groupOf(p.repo, p.cwd, hostKeyOf(p.surface.sessionManagerId))).pending.push(p);
  for (const a of archived) at(groupOf(a.repo, a.cwd, hostKeyOf(a.sessionManagerId))).archived.push(a);
  const latest = (g: ReviewGroup) => [
    ...g.pending.map((p) => p.since), ...g.archived.map((a) => a.closedAt)
  ].sort().pop() ?? '';
  for (const g of groups.values()) g.archived.sort((a, b) => b.closedAt.localeCompare(a.closedAt));
  return [...groups.values()].sort((a, b) =>
    (b.pending.length > 0 ? 1 : 0) - (a.pending.length > 0 ? 1 : 0) || latest(b).localeCompare(latest(a)));
}

export const OUTCOME_LABEL: Record<ReviewOutcome, string> = {
  submitted: 'Answered',
  dismissed: 'Dismissed',
  withdrawn: 'Withdrawn'
};

/** One line of an answer: what it is about, and what was said. */
export interface AnswerLine {
  label: string;
  value: string;
}

const HIDDEN_KEYS = new Set(['seconds', 'round', 'sid']);

function flatten(v: unknown, labelOf: (s: string) => string): string {
  if (v === null || v === undefined) return '';
  if (typeof v === 'string') return labelOf(v);
  if (typeof v === 'number' || typeof v === 'boolean') return String(v);
  if (Array.isArray(v)) return v.map((x) => flatten(x, labelOf)).filter(Boolean).join(', ');
  const o = v as Record<string, unknown>;
  return Object.entries(o)
    .filter(([k]) => !HIDDEN_KEYS.has(k))
    .map(([k, x]) => {
      const s = flatten(x, labelOf);
      return s ? `${k}: ${s}` : '';
    })
    .filter(Boolean)
    .join('; ');
}

/**
 * What the user answered, readable: the pressed action, then each value under the label the
 * question gave it — a form's field labels, an interview's question titles with option ids shown
 * as their labels. Anything else is shown as it came. Never interprets beyond relabelling.
 */
export function answerLines(entry: Pick<ArchivedReview, 'actionLabel' | 'actionId' | 'values' | 'data' | 'outcome'>): AnswerLine[] {
  const lines: AnswerLine[] = [];
  if (entry.outcome !== 'submitted') return lines;
  const action = entry.actionLabel ?? entry.actionId;
  if (action) lines.push({ label: 'Answer', value: action });
  const values = entry.values;
  if (!values) return lines;
  const data = entry.data ?? {};

  const questions = Array.isArray(data.questions) ? (data.questions as Array<Record<string, unknown>>) : [];
  const answers = obj(values.answers);
  if (answers) {
    for (const [qid, a] of Object.entries(answers)) {
      const q = questions.find((x) => x?.id === qid);
      const options = Array.isArray(q?.options) ? (q!.options as Array<Record<string, unknown>>) : [];
      const labelOf = (s: string) => str(options.find((o) => o?.id === s)?.label) ?? s;
      const value = obj(a)?.leftEmpty ? '(left empty)' : obj(a)?.skipped ? '(skipped)' : obj(a)?.delegated ? '(left to the agent)' : flatten(a, labelOf);
      if (value) lines.push({ label: str(q?.title) ?? qid, value });
    }
    for (const [k, v] of Object.entries(values)) {
      if (k === 'answers' || HIDDEN_KEYS.has(k)) continue;
      const value = flatten(v, (s) => s);
      if (value) lines.push({ label: k, value });
    }
    return lines;
  }

  const fields = Array.isArray(data.fields) ? (data.fields as Array<Record<string, unknown>>) : [];
  for (const [k, v] of Object.entries(values)) {
    if (HIDDEN_KEYS.has(k)) continue;
    const value = flatten(v, (s) => s);
    if (!value) continue;
    lines.push({ label: str(fields.find((f) => f?.name === k)?.label) ?? k, value });
  }
  return lines;
}

/** "3m", "2h", "4d": how long ago, for a list row. */
export function ago(iso: string, now = Date.now()): string {
  const t = Date.parse(iso);
  if (Number.isNaN(t)) return '';
  const s = Math.max(0, Math.round((now - t) / 1000));
  if (s < 60) return 'now';
  if (s < 3600) return `${Math.floor(s / 60)}m`;
  if (s < 86400) return `${Math.floor(s / 3600)}h`;
  return `${Math.floor(s / 86400)}d`;
}
