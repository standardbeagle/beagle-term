import { describe, it, expect } from 'vitest';
import { applyWatchEvent, type ScreenState } from './screen-model';
import { isWebUrl, layoutScreen, pathLabel, segmentsByRow, type LogicalLine } from './screen-layout';
import { loadWrap, saveWrap, wrapsNow, WRAP_STORAGE_KEY } from './term-wrap';

function screen(lines: string[], extra: Record<string, unknown> = {}): ScreenState {
  return applyWatchEvent(null, {
    type: 'snapshot',
    seq: 1,
    cols: 10,
    rows: lines.length,
    cursor: { row: 0, col: 0, visible: false },
    lines,
    ...extra
  })!;
}

const textOf = (l: LogicalLine) => l.segments.map((s) => s.text).join('');
const links = (ls: LogicalLine[]) => ls.flatMap((l) => l.segments.filter((s) => s.link).map((s) => ({ text: s.text, link: s.link })));

describe('the wrap view', () => {
  it('joins the rows the terminal soft-wrapped into the line the program printed, and only those', () => {
    const s = screen(['0123456789', 'abcdefghij', 'KLM', 'next line', 'other'], { wrapped: [1, 2] });
    const lines = layoutScreen(s);
    expect(lines.map((l) => [l.first, l.last])).toEqual([[0, 2], [3, 3], [4, 4]]);
    expect(textOf(lines[0])).toBe('0123456789abcdefghijKLM');
  });

  it('keeps the spaces a wrapped row ended with (rows come right-trimmed)', () => {
    const s = screen(['echo a   ', 'b'], { wrapped: [1] });
    expect(textOf(layoutScreen(s)[0])).toBe('echo a    b');
  });

  it('a daemon that does not say which rows wrapped: every row is its own line', () => {
    const s = screen(['0123456789', 'abc']);
    expect(layoutScreen(s)).toHaveLength(2);
  });

  it('a delta can make a row a continuation, or stop it being one', () => {
    let s: ScreenState | null = screen(['0123456789', 'abc', ''], { wrapped: [1] });
    s = applyWatchEvent(s, { type: 'delta', seq: 2, changes: [{ row: 1, text: 'abc' }, { row: 2, text: 'x', wrapped: true }] })!;
    expect(s.wrapped).toEqual([false, false, true]);
    expect(layoutScreen(s).map((l) => [l.first, l.last])).toEqual([[0, 0], [1, 2]]);
  });

  it('marks the cursor cell inline, past the text too, and trims blank lines below it', () => {
    const s = screen(['$ ls', '', '', ''], { cursor: { row: 0, col: 6, visible: true } });
    const lines = layoutScreen(s, { cursor: true, trimBottom: true });
    expect(lines).toHaveLength(1);
    const cur = lines[0].segments.filter((x) => x.cursor);
    expect(cur).toHaveLength(1);
    expect(textOf(lines[0])).toBe('$ ls   ');
    expect(cur[0].text).toBe(' ');
    const before = lines[0].segments.slice(0, lines[0].segments.indexOf(cur[0])).map((x) => x.text).join('');
    expect(before.length).toBe(6);
  });

  it('a horizontal rule or box edge is a rule (clipped, not wrapped); prose with a dash is not', () => {
    expect(layoutScreen(screen(['──────────────────────']))[0].rule).toBe(true);
    expect(layoutScreen(screen(['╭────────────────╮']))[0].rule).toBe(true);
    expect(layoutScreen(screen(['a -- b']))[0].rule).toBe(false);
  });
});

describe('links on the phone, found as the desktop finds them', () => {
  it('a web address, joined across the rows the terminal wrapped it onto', () => {
    const s = screen(['see https:', '//example.', 'com/x ok'], { wrapped: [1, 2] });
    const found = links(layoutScreen(s));
    expect(found.every((f) => f.link?.kind === 'url' && f.link.url === 'https://example.com/x')).toBe(true);
    expect(found.map((f) => f.text).join('')).toBe('https://example.com/x');
    // In the grid the same link is drawn on each row it covers.
    const rows = segmentsByRow(layoutScreen(s), 3);
    expect(rows.map((r) => r.filter((x) => x.link).map((x) => x.text).join(''))).toEqual(['https:', '//example.', 'com/x']);
  });

  it('an OSC 8 hyperlink opens its target, never its text, and only a web target is a link', () => {
    const s = screen(['click here now'], {
      cols: 40,
      runs: [[{ t: 'click ' }, { t: 'here', href: 'https://sign.in/x' }, { t: ' now' }]]
    });
    expect(links(layoutScreen(s))).toEqual([{ text: 'here', link: { kind: 'url', url: 'https://sign.in/x' } }]);

    const bad = screen(['click here'], { cols: 40, runs: [[{ t: 'click ' }, { t: 'here', href: 'javascript:alert(1)' }]] });
    expect(links(layoutScreen(bad))).toEqual([]);
  });

  it('a file path with its line and column, as the desktop terminal links it', () => {
    const s = screen(['error in src/lib/app.ts:12:4 here'], { cols: 60 });
    expect(links(layoutScreen(s))).toEqual([
      { text: 'src/lib/app.ts:12:4', link: { kind: 'path', path: 'src/lib/app.ts', line: 12, column: 4 } }
    ]);
    expect(pathLabel({ kind: 'path', path: 'a/b.ts', line: 3 })).toBe('a/b.ts:3');
  });

  it('a URL is never also read as a path; prose, versions and slash commands are not links', () => {
    const s = screen(['https://x.dev/a/b.ts and v1.2.3 and/or /claude'], { cols: 80 });
    expect(links(layoutScreen(s)).map((f) => f.link)).toEqual([{ kind: 'url', url: 'https://x.dev/a/b.ts' }]);
  });

  it('only http(s) is a web link', () => {
    expect(isWebUrl('https://a.b')).toBe(true);
    expect(isWebUrl('http://localhost:3000')).toBe(true);
    expect(isWebUrl('javascript:alert(1)')).toBe(false);
    expect(isWebUrl('file:///etc/hosts')).toBe(false);
    expect(isWebUrl(undefined)).toBe(false);
  });
});

describe('the wrap choice', () => {
  it('wraps by default, remembers the grid, and a full-screen program always gets the grid', () => {
    const store = new Map<string, string>();
    const kv = { getItem: (k: string) => store.get(k) ?? null, setItem: (k: string, v: string) => void store.set(k, v) };
    expect(loadWrap(kv)).toBe(true);
    saveWrap(false, kv);
    expect(store.get(WRAP_STORAGE_KEY)).toBe('grid');
    expect(loadWrap(kv)).toBe(false);
    expect(wrapsNow(true, false)).toBe(true);
    expect(wrapsNow(true, true)).toBe(false);
    expect(wrapsNow(false, false)).toBe(false);
  });
});
