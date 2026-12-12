import { describe, it, expect } from 'vitest';
import { resolve } from 'node:path';
import { LOG_FORMAT, MAX_ENTRIES, parseGitLog, readChangelog } from './changelog-gen';
import { parseChangelog } from '../mobile/changelog';

const F = '\x1f';
const R = '\x1e';
const sha = (c: string) => c.repeat(40);

describe('the build writes the phone’s changelog', () => {
  it('takes a merged PR’s title and number, never its branch', () => {
    const out =
      `${sha('a')}${F}2026-12-11T19:57:14-06:00${F}Merge pull request #230 from standardbeagle/feat/secret-branch${F}feat(web): phone cards lead with project\n\nbody detail${R}\n` +
      `${sha('b')}${F}2026-12-11T19:00:00-06:00${F}fix: a squash merge (#229)${F}${R}\n` +
      `${sha('c')}${F}2026-12-11T18:00:00-06:00${F}Merge branch 'private-name' into main${F}${R}\n` +
      `${sha('d')}${F}2026-12-11T17:00:00-06:00${F}docs: a direct commit${F}Signed-off-by: someone <a@b.c>${R}\n`;
    const entries = parseGitLog(out);
    expect(entries).toEqual([
      { c: sha('a'), d: '2026-12-11T19:57:14-06:00', t: 'feat(web): phone cards lead with project', pr: 230 },
      { c: sha('b'), d: '2026-12-11T19:00:00-06:00', t: 'fix: a squash merge', pr: 229 },
      { c: sha('c'), d: '2026-12-11T18:00:00-06:00', t: null },
      { c: sha('d'), d: '2026-12-11T17:00:00-06:00', t: 'docs: a direct commit' }
    ]);
    const text = JSON.stringify(entries);
    expect(text).not.toContain('secret-branch');
    expect(text).not.toContain('private-name');
    expect(text).not.toContain('a@b.c');
    expect(text).not.toContain('body detail');
    expect(LOG_FORMAT).not.toMatch(/%a[en]/); // no author name or email asked of git
  });

  it('is bounded', () => {
    const many = Array.from({ length: 300 }, (_, i) => `${i.toString(16).padStart(40, '0')}${F}2026-01-01T00:00:00Z${F}feat: n${i}${F}${R}`).join('\n');
    expect(parseGitLog(many)).toHaveLength(MAX_ENTRIES);
  });

  it('from this checkout: well formed, bounded, and what the phone reads back unchanged', () => {
    const log = readChangelog(resolve(__dirname, '..', '..'));
    expect(log.entries.length).toBeLessThanOrEqual(MAX_ENTRIES);
    if (!log.head) return; // no git here (a source tarball): an empty list, which is valid too
    expect(log.head).toMatch(/^[0-9a-f]{40}$/);
    expect(log.entries.length).toBeGreaterThan(0);
    expect(log.entries[0].c).toBe(log.head);
    const served = JSON.parse(JSON.stringify(log));
    expect(parseChangelog(served)).toEqual(served);
    for (const e of log.entries) {
      expect(e.c).toMatch(/^[0-9a-f]{40}$/);
      expect(Number.isNaN(Date.parse(e.d))).toBe(false);
      if (e.t) expect(e.t).not.toMatch(/^Merge (pull request|branch)/);
    }
  });

  it('is empty, not an error, where git cannot answer', () => {
    expect(readChangelog('/nonexistent-dir-for-changelog-test')).toEqual({ head: null, entries: [] });
  });
});
