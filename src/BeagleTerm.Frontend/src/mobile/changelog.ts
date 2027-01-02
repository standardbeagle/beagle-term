/**
 * "What's new" after the phone moves onto a newer build (docs/design/web-client/DESIGN.md, "Updates").
 *
 * The list itself, and how it is read and grouped, is shared with the window (`$lib/utils/changelog`) and re-exported
 * here. Each bundle also carries the commit it was built from (`__BEAGLE_COMMIT__`), so the page knows which entry it is.
 *
 * The page remembers the last commit it ran (`RAN_KEY`). A launch on a different commit records the move
 * (`NEWS_KEY`, unseen until the user opens "What's new"), whichever way the move happened — the automatic update, a
 * Refresh, or the app reopened after a deploy. Nothing is shown on load: a dot, and the "Updated" chip, lead to it.
 */
import type { Changelog, ChangelogEntry } from '$lib/utils/changelog';

export * from '$lib/utils/changelog';

/** localStorage: the commit this phone last ran. */
export const RAN_KEY = 'beagle.mobile.ran-commit';
/** localStorage: the last move between builds, `{from, to, seen}`. */
export const NEWS_KEY = 'beagle.mobile.whats-new';
/** Shown when the build the phone came from is not in the list (too old, or unknown). */
export const FALLBACK_COUNT = 20;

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
