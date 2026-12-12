/**
 * Writes the phone's "What's new" list at build time (`src/mobile/changelog.ts` reads it): the first-parent history
 * of the checkout being built, newest first, bounded to {@link MAX_ENTRIES}. Each entry is a merged PR's title and
 * number (GitHub's merge commit carries the title as its body's first line; a squash merge's subject ends in
 * `(#123)`) or a commit's subject, with its commit and date.
 *
 * Only text that is already public in this repository: titles and subjects. Never a body past the PR title, an
 * author, an email, or a branch name — the "Merge pull request #N from owner/branch" subject is dropped for its body,
 * and any other merge's subject (it names branches) becomes an entry with no title, which only marks a position.
 *
 * Used by vite.config.ts (build and dev server); runs in Node, never in the page.
 */
import { execFileSync } from 'node:child_process';
import type { Changelog, ChangelogEntry } from '../mobile/changelog';

export const MAX_ENTRIES = 200;
const FIELD = '\x1f';
const RECORD = '\x1e';
/** `git log` format the parser reads: commit, committer date, subject, body. */
export const LOG_FORMAT = `%H${FIELD}%cI${FIELD}%s${FIELD}%b${RECORD}`;

/** Parses `git log --format=LOG_FORMAT` output. Pure, for tests. */
export function parseGitLog(out: string, max = MAX_ENTRIES): ChangelogEntry[] {
  const entries: ChangelogEntry[] = [];
  for (const record of out.split(RECORD)) {
    if (entries.length >= max) break;
    const [c, d, subject = '', body = ''] = record.replace(/^\s+/, '').split(FIELD);
    if (!c || !/^[0-9a-f]{40,64}$/.test(c) || !d) continue;
    const merge = /^Merge pull request #(\d+) from \S+/.exec(subject);
    if (merge) {
      const title = body.split('\n').map((l) => l.trim()).find((l) => l) ?? null;
      entries.push({ c, d, t: title ? title.slice(0, 200) : null, pr: Number(merge[1]) });
      continue;
    }
    if (/^Merge (branch|remote-tracking branch|tag|commit) /.test(subject)) {
      entries.push({ c, d, t: null });
      continue;
    }
    const squash = /^(.*\S)\s+\(#(\d+)\)$/.exec(subject);
    entries.push(squash ? { c, d, t: squash[1].slice(0, 200), pr: Number(squash[2]) } : { c, d, t: subject.slice(0, 200) || null });
  }
  return entries;
}

/** The changelog of the checkout at `cwd`; an empty one when git cannot say (a tarball, no git). */
export function readChangelog(cwd: string, max = MAX_ENTRIES): Changelog {
  try {
    const run = (args: string[]) =>
      execFileSync('git', args, { cwd, encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'], maxBuffer: 16 * 1024 * 1024 });
    const head = run(['rev-parse', 'HEAD']).trim();
    const out = run(['log', '--first-parent', `-n${max}`, `--format=${LOG_FORMAT}`, 'HEAD']);
    return { head: /^[0-9a-f]{40,64}$/.test(head) ? head : null, entries: parseGitLog(out, max) };
  } catch {
    return { head: null, entries: [] };
  }
}
