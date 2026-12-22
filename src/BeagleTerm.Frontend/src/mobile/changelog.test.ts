import { describe, it, expect } from 'vitest';
import {
  FALLBACK_COUNT,
  NEWS_KEY,
  RAN_KEY,
  changeOf,
  changesBetween,
  grouped,
  markNewsSeen,
  noteLaunch,
  parseChangelog,
  readNews,
  textRuns,
  type Changelog
} from './changelog';

/** Distinct from their first characters, as real commits are. */
const sha = (n: number) => (n.toString(16) + 'f').padEnd(40, '0');
/** Newest first: entry i is commit sha(100 - i). */
function log(n: number, title = (i: number) => `feat: change ${100 - i}`): Changelog {
  return {
    head: sha(100),
    entries: Array.from({ length: n }, (_, i) => ({ c: sha(100 - i), d: '2026-12-11T10:00:00Z', t: title(i), pr: 100 - i }))
  };
}

function memory() {
  const m = new Map<string, string>();
  return { getItem: (k: string) => m.get(k) ?? null, setItem: (k: string, v: string) => void m.set(k, v), removeItem: (k: string) => void m.delete(k) };
}

describe('the entries between build A and build B', () => {
  it('are everything after A up to and including B, newest first', () => {
    const s = changesBetween(log(10), sha(96), sha(99));
    expect(s.kind).toBe('between');
    expect(s.entries.map((e) => e.pr)).toEqual([99, 98, 97]);
  });

  it('accept short commits', () => {
    expect(changesBetween(log(10), sha(96).slice(0, 12), sha(100).slice(0, 7)).entries.map((e) => e.pr)).toEqual([100, 99, 98, 97]);
  });

  it('are none for identical builds', () => {
    expect(changesBetween(log(10), sha(98), sha(98))).toEqual({ kind: 'same', entries: [] });
  });

  it('are the latest few, with a note, when A is unknown or not in the list', () => {
    const unknown = changesBetween(log(50), 'f'.repeat(40), sha(100));
    expect(unknown.kind).toBe('latest');
    expect(unknown.entries).toHaveLength(FALLBACK_COUNT);
    expect(unknown.entries[0].pr).toBe(100);
    expect(changesBetween(log(50), null, null).kind).toBe('latest');
    // A newer than B (a downgrade) proves nothing about what is new.
    expect(changesBetween(log(10), sha(99), sha(97)).kind).toBe('latest');
  });

  it('skip merges that name no PR', () => {
    const l = log(4);
    l.entries[1].t = null;
    expect(changesBetween(l, sha(97), sha(100)).entries.map((e) => e.pr)).toEqual([100, 98]);
  });
});

describe('grouping', () => {
  it('leads with new things and fixes, and folds the rest under Other', () => {
    const g = grouped([
      { c: sha(1), d: 'x', t: 'feat(mobile): a change log' },
      { c: sha(2), d: 'x', t: 'fix: Ctrl+C on remote terminals' },
      { c: sha(3), d: 'x', t: 'chore(deps): bump' },
      { c: sha(4), d: 'x', t: 'test(e2e): steadier' },
      { c: sha(5), d: 'x', t: 'ci: release' },
      { c: sha(6), d: 'x', t: 'Plain words with no prefix' }
    ]);
    expect(g.feat.map((c) => c.text)).toEqual(['a change log', 'Plain words with no prefix']);
    expect(g.fix.map((c) => c.text)).toEqual(['Ctrl+C on remote terminals']);
    expect(g.other.map((c) => c.text)).toEqual(['bump', 'steadier', 'release']);
    expect(changeOf({ c: sha(1), d: 'x', t: 'feat(mobile)!: breaking', pr: 7 })).toMatchObject({ scope: 'mobile', text: 'breaking', pr: 7 });
  });
});

describe('the served list', () => {
  it('is made safe', () => {
    const l = parseChangelog({ head: sha(1), entries: [{ c: sha(1), d: 'd', t: 'x', pr: 3 }, { c: 'not-a-sha', d: 'd' }, { c: sha(2), d: 'd', t: '', pr: -1 }, null] });
    expect(l).toEqual({ head: sha(1), entries: [{ c: sha(1), d: 'd', t: 'x', pr: 3 }, { c: sha(2), d: 'd', t: null }] });
    expect(parseChangelog('nope')).toBeNull();
    expect(parseChangelog({ entries: 'x' })).toBeNull();
  });
});

describe('the phone remembers the build it ran', () => {
  it('a first launch has nothing to say; a launch on another commit records the move, unseen until viewed', () => {
    const local = memory();
    expect(noteLaunch(local, sha(1))).toBeNull();
    expect(local.getItem(RAN_KEY)).toBe(sha(1));
    expect(noteLaunch(local, sha(1))).toBeNull();
    expect(noteLaunch(local, sha(2))).toEqual({ from: sha(1), to: sha(2), seen: false });
    // A reload of the same build keeps the dot.
    expect(noteLaunch(local, sha(2))).toEqual({ from: sha(1), to: sha(2), seen: false });
    expect(markNewsSeen(local)).toEqual({ from: sha(1), to: sha(2), seen: true });
    expect(readNews(local)?.seen).toBe(true);
  });

  it('two updates between looks show both', () => {
    const local = memory();
    noteLaunch(local, sha(1));
    noteLaunch(local, sha(2));
    expect(noteLaunch(local, sha(3))).toEqual({ from: sha(1), to: sha(3), seen: false });
    markNewsSeen(local);
    expect(noteLaunch(local, sha(4))).toEqual({ from: sha(3), to: sha(4), seen: false });
  });

  it('survives storage that cannot be read', () => {
    const local = memory();
    local.setItem(NEWS_KEY, '{not json');
    expect(readNews(local)).toBeNull();
    expect(noteLaunch(null, sha(1))).toBeNull();
  });
});

describe('a title with code in it', () => {
  it('reads backticked runs as code and keeps an unpaired backtick as written', () => {
    expect(textRuns('run `bctl msg send` again')).toEqual([
      { text: 'run ', code: false },
      { text: 'bctl msg send', code: true },
      { text: ' again', code: false }
    ]);
    expect(textRuns('`a``b`')).toEqual([{ text: 'a', code: true }, { text: 'b', code: true }]);
    expect(textRuns('a stray ` tick')).toEqual([{ text: 'a stray ` tick', code: false }]);
    expect(textRuns('')).toEqual([]);
  });
});
