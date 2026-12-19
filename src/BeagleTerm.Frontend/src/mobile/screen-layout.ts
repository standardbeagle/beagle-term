/**
 * How the phone lays out a watched screen (`WatchScreen.svelte`), and which parts of it are links. Pure.
 *
 * The phone shows the desktop terminal's own rows and never resizes it (DESIGN.md "Mobile UI › Terminal view"). Two
 * presentations of those rows:
 *
 *  - **wrap** (the default): the rows the terminal soft-wrapped are joined back into the logical line the program
 *    printed (`ScreenState.wrapped`, from the daemon's emulator), and each logical line wraps again at the PHONE's
 *    width, at a readable size. Nothing is sent anywhere: the desktop keeps its cols×rows. A line the program broke
 *    with a real newline stays broken — nothing on screen says the halves belong together.
 *  - **grid**: the exact cols×rows, fitted to the width with pinch zoom — what a full-screen program (an editor,
 *    `htop`, anything on the alternate screen) needs, since its layout IS the grid.
 *
 * Links are found the way the desktop terminal finds them, with the same detectors, so a link there is a link here:
 * an OSC 8 hyperlink (the run's `href`, which the daemon only sends for http(s)), a printed web address
 * (`link-scan.ts`, the desktop's keyboard link list), and a file path with an optional `:line[:col]`
 * (`agent-path-links.ts`, the desktop's `path-links.ts`). They are found on the LOGICAL line in both presentations,
 * so an address the terminal wrapped is one link across its rows.
 */
import type { PreviewRun } from '$lib/utils/preview-style';
import { findPaths } from '$lib/utils/agent-path-links';
import { urlsIn } from '$lib/utils/link-scan';
import { rowRuns, type ScreenState } from './screen-model';

export type ScreenLink =
  | { kind: 'url'; url: string }
  | { kind: 'path'; path: string; line?: number; column?: number };

/** One piece of a row: text drawn in one style, perhaps part of a link, perhaps the cursor's cell. */
export interface Segment {
  /** The screen row it is drawn from. */
  row: number;
  text: string;
  /** Its style; null is the default. */
  run: PreviewRun | null;
  link?: ScreenLink;
  /** The cell under the cursor (wrap only: the grid draws its cursor over the cells). */
  cursor?: boolean;
}

/** A line as the program printed it: one row, or a row and the rows the terminal wrapped it onto. */
export interface LogicalLine {
  first: number;
  last: number;
  segments: Segment[];
  /**
   * The line is a horizontal rule or a box edge (`────`, `╭───╮`): wrapping it at the phone's width would draw two
   * or three rules for one, so the wrap view clips it instead.
   */
  rule: boolean;
}

/** An http(s) address a tap may open in the phone's browser; anything else is not a link. */
export function isWebUrl(value: string | undefined): value is string {
  if (!value || value.length > 2083) return false;
  try {
    const u = new URL(value);
    return u.protocol === 'https:' || u.protocol === 'http:';
  } catch {
    return false;
  }
}

const RULE = /^[\s─━═╌╍┄┅┈┉\-_╭╮╰╯┌┐└┘├┤┬┴┼╔╗╚╝│┃║]+$/;
const RULE_CHARS = /[─━═╌╍┄┅┈┉]/g;

/** At least this many rule characters make a line a rule (a short `--` in prose is not). */
const RULE_MIN = 8;

function isRule(text: string): boolean {
  return RULE.test(text) && (text.match(RULE_CHARS)?.length ?? 0) >= RULE_MIN;
}

/** The plain-text pieces of one row, in its styles where they spell its text. */
function rowSegments(screen: ScreenState, row: number): Segment[] {
  const runs = rowRuns(screen, row);
  if (runs) return runs.filter((r) => r.t.length > 0).map((r) => ({ row, text: r.t, run: r }));
  const text = screen.lines[row] ?? '';
  return text ? [{ row, text, run: null }] : [];
}

/** Splits the segments so that one boundary falls at character `at` of their concatenation. */
function splitAt(segments: Segment[], at: number): void {
  let pos = 0;
  for (let i = 0; i < segments.length; i++) {
    const s = segments[i];
    const end = pos + s.text.length;
    if (at > pos && at < end) {
      segments.splice(i, 1, { ...s, text: s.text.slice(0, at - pos) }, { ...s, text: s.text.slice(at - pos) });
      return;
    }
    if (at <= pos) return;
    pos = end;
  }
}

interface Span {
  start: number;
  end: number;
  link: ScreenLink;
}

/** Every link on a logical line's text: OSC 8 runs first, then addresses, then paths, none overlapping. */
function linksOn(text: string, segments: Segment[]): Span[] {
  const spans: Span[] = [];
  const free = (start: number, end: number) => spans.every((s) => end <= s.start || start >= s.end);

  let pos = 0;
  for (const s of segments) {
    const href = s.run?.href;
    if (isWebUrl(href)) {
      // Adjacent runs of one link (a style change inside it) are one link.
      const last = spans[spans.length - 1];
      if (last && last.end === pos && last.link.kind === 'url' && last.link.url === href) last.end = pos + s.text.length;
      else spans.push({ start: pos, end: pos + s.text.length, link: { kind: 'url', url: href } });
    }
    pos += s.text.length;
  }

  let from = 0;
  for (const url of urlsIn(text)) {
    const start = text.indexOf(url, from);
    if (start < 0) continue;
    from = start + url.length;
    if (isWebUrl(url) && free(start, start + url.length)) spans.push({ start, end: start + url.length, link: { kind: 'url', url } });
  }

  if (/[/\\.]/.test(text)) {
    for (const m of findPaths(text)) {
      if (!free(m.start, m.end)) continue;
      const link: ScreenLink = { kind: 'path', path: m.path };
      if (m.line !== undefined) link.line = m.line;
      if (m.column !== undefined) link.column = m.column;
      spans.push({ start: m.start, end: m.end, link });
    }
  }
  return spans.sort((a, b) => a.start - b.start);
}

export interface LayoutOptions {
  /** Mark the cursor's cell as a segment of its own (the wrap view draws it inline). */
  cursor?: boolean;
  /** Drop blank lines below the last one with text or the cursor (the wrap view: nothing to read there). */
  trimBottom?: boolean;
}

/**
 * The screen as logical lines of segments, links marked. A row that continues onto the next is padded to the
 * terminal's width first, so its text joins the next row's exactly where the terminal broke it (rows come
 * right-trimmed, and the spaces trimmed off a wrapped row's end are real).
 */
export function layoutScreen(screen: ScreenState, options: LayoutOptions = {}): LogicalLine[] {
  const out: LogicalLine[] = [];
  const cursorOn = options.cursor && screen.cursor.visible && !screen.exited;
  for (let first = 0; first < screen.rows; ) {
    let last = first;
    while (last + 1 < screen.rows && screen.wrapped[last + 1]) last++;

    const segments: Segment[] = [];
    let cursorAt = -1;
    let offset = 0;
    for (let row = first; row <= last; row++) {
      const own = rowSegments(screen, row);
      let length = own.reduce((n, s) => n + s.text.length, 0);
      segments.push(...own);
      if (cursorOn && row === screen.cursor.row) {
        if (screen.cursor.col >= length) {
          // Past the row's text: the spaces up to it are drawn, then the cursor's own cell.
          segments.push({ row, text: ' '.repeat(screen.cursor.col - length + 1), run: null });
          length = screen.cursor.col + 1;
        }
        cursorAt = offset + screen.cursor.col;
      }
      if (row < last && length < screen.cols) {
        segments.push({ row, text: ' '.repeat(screen.cols - length), run: null });
        length = screen.cols;
      }
      offset += length;
    }

    const text = segments.map((s) => s.text).join('');
    const spans = linksOn(text, segments);
    for (const span of spans) {
      splitAt(segments, span.start);
      splitAt(segments, span.end);
    }
    if (cursorAt >= 0) {
      splitAt(segments, cursorAt);
      splitAt(segments, cursorAt + 1);
    }
    // Segments are made per row and only ever split, so each still belongs to one row.
    let pos = 0;
    for (const s of segments) {
      const end = pos + s.text.length;
      const span = spans.find((sp) => pos >= sp.start && end <= sp.end);
      if (span) s.link = span.link;
      if (pos === cursorAt && s.text.length === 1) s.cursor = true;
      pos = end;
    }
    out.push({ first, last, segments, rule: isRule(text) });
    first = last + 1;
  }

  if (options.trimBottom) {
    const keep = Math.max(
      screen.cursor.visible && !screen.exited ? screen.cursor.row : -1,
      ...out.filter((l) => l.segments.some((s) => s.text.trim() !== '')).map((l) => l.last)
    );
    while (out.length > 1 && out[out.length - 1].first > keep) out.pop();
  }
  return out;
}

/** A logical line's segments, per screen row (the grid view draws each row on its own). */
export function segmentsByRow(lines: LogicalLine[], rows: number): Segment[][] {
  const out: Segment[][] = Array.from({ length: rows }, () => []);
  for (const line of lines) for (const s of line.segments) if (s.row >= 0 && s.row < rows) out[s.row].push(s);
  return out;
}

/** What a tap on a path offers to copy: the path with its line, as it was printed (`src/a.ts:12`). */
export function pathLabel(link: Extract<ScreenLink, { kind: 'path' }>): string {
  if (link.line === undefined) return link.path;
  return link.column === undefined ? `${link.path}:${link.line}` : `${link.path}:${link.line}:${link.column}`;
}
