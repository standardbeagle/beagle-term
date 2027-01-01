/**
 * The list of changes a build carries, for the window's "What's new…" (`ChangelogDialog.svelte`) and the phone's "What's
 * new" (`src/mobile/changelog.ts`).
 *
 * The page has no repository, so it is served the list: `/changelog.json`, written by the Vite build from git
 * (`src/changelog-build/changelog-gen.ts`): the first-parent history, newest first, each entry a merged PR's title (or a
 * commit's subject), its number and date — never a body, an author or a branch name.
 */

export const CHANGELOG_PATH = '/changelog.json';

export interface ChangelogEntry {
  /** The commit (full hash). */
  c: string;
  /** ISO date it was merged. */
  d: string;
  /** The PR title or commit subject; null for a merge that names no PR (it only marks a position). */
  t: string | null;
  /** The PR number, when there is one. */
  pr?: number;
}

export interface Changelog {
  /** The commit the build was made from. */
  head: string | null;
  /** First-parent history, newest first, bounded. */
  entries: ChangelogEntry[];
}

/** A changelog as served, made safe. */
export function parseChangelog(raw: unknown): Changelog | null {
  const o = raw && typeof raw === 'object' ? (raw as Record<string, unknown>) : null;
  if (!o || !Array.isArray(o.entries)) return null;
  const entries: ChangelogEntry[] = [];
  for (const e of o.entries.slice(0, 1000)) {
    const r = e && typeof e === 'object' ? (e as Record<string, unknown>) : null;
    if (!r || typeof r.c !== 'string' || !/^[0-9a-f]{7,64}$/.test(r.c) || typeof r.d !== 'string') continue;
    entries.push({
      c: r.c,
      d: r.d,
      t: typeof r.t === 'string' && r.t ? r.t.slice(0, 300) : null,
      ...(typeof r.pr === 'number' && Number.isInteger(r.pr) && r.pr > 0 ? { pr: r.pr } : {})
    });
  }
  return { head: typeof o.head === 'string' && o.head ? o.head : null, entries };
}

export type Group = 'feat' | 'fix' | 'other';

export interface Change {
  group: Group;
  /** The title without its conventional prefix. */
  text: string;
  /** The prefix's scope (`feat(mobile): …` → `mobile`). */
  scope: string | null;
  pr: number | null;
  date: string;
}

const USER_VISIBLE: Record<string, Group> = { feat: 'feat', fix: 'fix' };

/** One entry, read for people: `feat(x): y` is a new thing, `fix:` a fix, any other prefix goes under Other. */
export function changeOf(e: ChangelogEntry): Change {
  const title = e.t ?? '';
  const m = /^([a-z]+)(?:\(([^)]{1,40})\))?!?:\s*(.+)$/i.exec(title);
  const type = m?.[1].toLowerCase();
  return {
    group: type ? (USER_VISIBLE[type] ?? 'other') : 'feat',
    text: m ? m[3] : title,
    scope: m?.[2] ?? null,
    pr: e.pr ?? null,
    date: e.d
  };
}

/** The changes by group, each newest first. A title with no prefix is treated as user-visible. */
export function grouped(entries: readonly ChangelogEntry[]): Record<Group, Change[]> {
  const out: Record<Group, Change[]> = { feat: [], fix: [], other: [] };
  for (const e of entries) {
    const c = changeOf(e);
    out[c.group].push(c);
  }
  return out;
}

/** A run of a change's text: plain words, or `code` as the title wrote it in backticks. */
export interface TextRun {
  text: string;
  code: boolean;
}

/**
 * A title's text split on its backticks, so `bctl msg send` reads as code instead of literal backticks. An unpaired
 * backtick is kept as written.
 */
export function textRuns(text: string): TextRun[] {
  const runs: TextRun[] = [];
  const re = /`([^`]+)`/g;
  let at = 0;
  for (let m = re.exec(text); m; m = re.exec(text)) {
    if (m.index > at) runs.push({ text: text.slice(at, m.index), code: false });
    runs.push({ text: m[1], code: true });
    at = m.index + m[0].length;
  }
  if (at < text.length) runs.push({ text: text.slice(at), code: false });
  return runs;
}

/**
 * The served list, or null when what came back is not one. Judged by its content alone: the packaged window's page is
 * answered by the web view's own scheme, where a response need not carry an HTTP status or a content type.
 */
export async function fetchChangelog(): Promise<Changelog | null> {
  const r = await fetch(CHANGELOG_PATH, { cache: 'no-store', credentials: 'same-origin' });
  try {
    return parseChangelog(JSON.parse(await r.text()));
  } catch {
    return null;
  }
}
