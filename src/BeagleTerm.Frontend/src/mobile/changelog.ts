/**
 * "What's new" after the phone moves onto a newer build (docs/design/web-client/DESIGN.md, "Updates").
 *
 * The phone has no repository, so the host serves the list: `/changelog.json`, written by the Vite build from git
 * (`src/changelog-build/changelog-gen.ts`): the first-parent history, newest first, each entry a merged PR's title (or a
 * commit's subject), its number and date — never a body, an author or a branch name. Each bundle also carries the
 * commit it was built from (`__BEAGLE_COMMIT__`), so the page knows which entry it is.
 *
 * The page remembers the last commit it ran (`RAN_KEY`). A launch on a different commit records the move
 * (`NEWS_KEY`, unseen until the user opens "What's new"), whichever way the move happened — the automatic update, a
 * Refresh, or the app reopened after a deploy. Nothing is shown on load: a dot, and the "Updated" chip, lead to it.
 */

export const CHANGELOG_PATH = '/changelog.json';
/** localStorage: the commit this phone last ran. */
export const RAN_KEY = 'beagle.mobile.ran-commit';
/** localStorage: the last move between builds, `{from, to, seen}`. */
export const NEWS_KEY = 'beagle.mobile.whats-new';
/** Shown when the build the phone came from is not in the list (too old, or unknown). */
export const FALLBACK_COUNT = 20;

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

export interface News {
  from: string;
  to: string;
  seen: boolean;
}

export type Selection =
  | { kind: 'same'; entries: [] }
  | { kind: 'between'; entries: ChangelogEntry[] }
  /** The build it came from is not in the list: the latest few, with a note. */
  | { kind: 'latest'; entries: ChangelogEntry[] };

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

const same = (a: string, b: string) => a.length >= 7 && b.length >= 7 && (a.startsWith(b) || b.startsWith(a));
const indexOf = (log: Changelog, commit: string) => log.entries.findIndex((e) => same(e.c, commit));

/**
 * The entries a move from `from` to `to` brought, newest first: everything after `from` up to and including `to`.
 * `to` not in the list counts from the newest entry; `from` not in the list (or not older than `to`) gives the latest
 * {@link FALLBACK_COUNT}. Entries that name nothing (a merge with no PR) are dropped.
 */
export function changesBetween(log: Changelog, from: string | null, to: string | null): Selection {
  const shown = (es: ChangelogEntry[]) => es.filter((e) => e.t);
  if (from && to && same(from, to)) return { kind: 'same', entries: [] };
  const top = to ? Math.max(0, indexOf(log, to)) : 0;
  const bottom = from ? indexOf(log, from) : -1;
  if (bottom > top) return { kind: 'between', entries: shown(log.entries.slice(top, bottom)) };
  return { kind: 'latest', entries: shown(log.entries.slice(top)).slice(0, FALLBACK_COUNT) };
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

type KV = Pick<Storage, 'getItem' | 'setItem' | 'removeItem'>;

/**
 * Called once per launch with the commit this page was built from: records a move from the commit the phone last
 * ran, and returns what there is to tell (or null). A move is kept, unseen, until {@link markNewsSeen}; a later move
 * replaces it but keeps the oldest unseen `from`, so two updates between looks show both.
 */
export function noteLaunch(local: KV | null, commit: string | null): News | null {
  if (!local || !commit) return readNews(local);
  try {
    const ran = local.getItem(RAN_KEY);
    local.setItem(RAN_KEY, commit);
    const prev = readNews(local);
    if (ran && !same(ran, commit)) {
      const from = prev && !prev.seen && same(prev.to, ran) ? prev.from : ran;
      const news: News = { from, to: commit, seen: false };
      local.setItem(NEWS_KEY, JSON.stringify(news));
      return news;
    }
    return prev;
  } catch {
    return null;
  }
}

export function readNews(local: KV | null): News | null {
  try {
    const raw = local?.getItem(NEWS_KEY);
    const n = raw ? (JSON.parse(raw) as Partial<News>) : null;
    return n && typeof n.from === 'string' && typeof n.to === 'string' ? { from: n.from, to: n.to, seen: n.seen === true } : null;
  } catch {
    return null;
  }
}

export function markNewsSeen(local: KV | null): News | null {
  const n = readNews(local);
  if (!n) return null;
  const seen = { ...n, seen: true };
  try {
    local?.setItem(NEWS_KEY, JSON.stringify(seen));
  } catch {
    // The dot stays until it can be remembered.
  }
  return seen;
}

/** The commit this bundle was built from. In the dev server only, E2E may name one (`window.__beagleMobileCommit`). */
export function ownCommit(): string | null {
  if (import.meta.env.DEV) {
    const forced = (globalThis as { __beagleMobileCommit?: unknown }).__beagleMobileCommit;
    if (typeof forced === 'string' && forced) return forced;
  }
  return typeof __BEAGLE_COMMIT__ === 'string' && __BEAGLE_COMMIT__ ? __BEAGLE_COMMIT__ : null;
}

export async function fetchChangelog(): Promise<Changelog | null> {
  const r = await fetch(CHANGELOG_PATH, { cache: 'no-store', credentials: 'same-origin' });
  if (!r.ok || !(r.headers.get('content-type') ?? '').includes('json')) return null;
  return parseChangelog(await r.json());
}
