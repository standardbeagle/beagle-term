/**
 * File paths in an agent's reply, made clickable: a click opens the file in the viewer (whose Edit
 * button switches to the editor) on the host the agent runs on.
 *
 * Detection is deliberately conservative — a link on something that is not a file is worse than no
 * link — so it takes a token only when its SHAPE says "path":
 *
 *   absolute   `/etc/hosts`, `/srv/app/main.go` (two segments, or one with an extension),
 *              `C:\Users\me\x.txt`, `C:/x/y`, `~/notes.md`
 *   relative   `./run.sh`, `../lib`, `src/lib/foo.ts` (a slash AND a file extension)
 *   bare name  `foo.ts:12` (with a line), or `package.json` when it is inline code
 *
 * and never URLs (`https://…`, `www.…`), version numbers (`1.2.3`), dates (`2026/11/25`), ratios,
 * slash commands (`/claude`) or prose like `and/or`, `Node.js`. A trailing `:line[:col]` or
 * `(line,col)` is recognised and split off.
 *
 * Pure apart from {@link linkifyPaths}, which only needs a DOM.
 */

export interface PathMatch {
  /** Offset of the link's first character in the text. */
  start: number;
  /** Offset just past the link's last character (the line suffix included). */
  end: number;
  /** The path as written, without a line suffix. */
  path: string;
  line?: number;
  column?: number;
}

const URL_LIKE = /:\/\/|^www\./i;
const PATH_CHARS = /^(?:[A-Za-z]:)?[\w.\-+@%=~/\\]+$/;
const EXTENSION = /\.[A-Za-z][A-Za-z0-9]{0,9}$/;
const LEADING = /^[("'`<[{]+/;
const TRAILING = /[)"'`>\]},;!?.:]+$/;
const TRAILING_NO_PAREN = /["'`>\]},;!?.:]+$/;
const LINE_COLON = /:(\d{1,7})(?::(\d{1,7}))?$/;
const LINE_PAREN = /\((\d{1,7})(?:,\s?(\d{1,7}))?\)$/;

/** Whether `path` is absolute on some host: POSIX root, a Windows drive, or the home directory. */
export function isAbsolutePath(path: string): boolean {
  return path.startsWith('/') || path.startsWith('~/') || /^[A-Za-z]:[\\/]/.test(path);
}

/**
 * Whether `candidate` (no line suffix) is shaped like a file path. `inCode`: the token is inline
 * code, which licenses a bare file name (`package.json`) that prose would not.
 */
export function classifyPath(candidate: string, inCode: boolean): boolean {
  if (candidate.length < 3 || candidate.length > 1024) return false;
  if (URL_LIKE.test(candidate) || !PATH_CHARS.test(candidate)) return false;
  if (!/[A-Za-z]/.test(candidate)) return false;

  if (/^[A-Za-z]:[\\/]./.test(candidate)) return true;
  if (/^~\/./.test(candidate)) return true;
  if (/^\.{1,2}[\\/]./.test(candidate)) return true;

  const segments = candidate.split(/[\\/]/);
  if (candidate.startsWith('/')) {
    if (candidate.startsWith('//')) return false;
    const parts = segments.slice(1);
    if (parts.at(-1) === '') parts.pop(); // a directory written with its trailing slash
    if (parts.some((p) => p === '')) return false;
    return parts.length >= 2 || EXTENSION.test(candidate);
  }

  if (segments.length > 1) {
    // Relative with a slash: every segment non-empty, and it names a file.
    if (segments.some((p) => p === '')) return false;
    if (/^\d+$/.test(segments[0])) return false;
    return EXTENSION.test(candidate) && /[A-Za-z]/.test(segments.at(-1)!.replace(EXTENSION, ''));
  }

  // A bare name: only in code, and it must look like name.ext (not `e.g`, not `v1.2`).
  return inCode && /^[\w\-+@]*[A-Za-z][\w\-+@]*(?:\.[\w\-]+)*\.[A-Za-z][A-Za-z0-9]{0,9}$/.test(candidate);
}

/** Every path in `text`, in order. `inCode` as for {@link classifyPath}. */
export function findPaths(text: string, inCode = false): PathMatch[] {
  const matches: PathMatch[] = [];
  const token = /\S+/g;
  let m: RegExpExecArray | null;
  while ((m = token.exec(text)) !== null) {
    let raw = m[0];
    let start = m.index;
    const lead = raw.match(LEADING)?.[0].length ?? 0;
    raw = raw.slice(lead);
    start += lead;

    // A line suffix first, so `foo.ts:12:` and `foo.ts(3,4).` keep their numbers.
    let body = raw.replace(TRAILING_NO_PAREN, '');
    let suffix = body.match(LINE_PAREN);
    if (!suffix) {
      body = body.replace(TRAILING, '');
      suffix = body.match(LINE_COLON);
    }
    let path = suffix ? body.slice(0, body.length - suffix[0].length) : body;
    const line = suffix ? Number(suffix[1]) : undefined;
    const column = suffix && suffix[2] !== undefined ? Number(suffix[2]) : undefined;
    if (!suffix) path = path.replace(TRAILING, '');
    // A bare name with a line number is a file reference even in prose (`foo.ts:12`).
    if (!classifyPath(path, inCode || line !== undefined)) continue;
    const end = start + (suffix ? body.length : path.length);
    matches.push({ start, end, path, ...(line !== undefined ? { line } : {}), ...(column !== undefined ? { column } : {}) });
  }
  return matches;
}

/**
 * The path to open: absolute as written; relative joined to the agent's directory on its host, in
 * that host's separator. Without a directory a relative path is returned as is — the host then
 * resolves it against the session's own cwd, which is the best remaining guess.
 */
export function resolveAgentPath(path: string, cwd: string | null | undefined): string {
  if (isAbsolutePath(path) || !cwd) return path;
  const windows = /^[A-Za-z]:[\\/]/.test(cwd) || (cwd.includes('\\') && !cwd.includes('/'));
  const sep = windows ? '\\' : '/';
  const root = windows ? cwd.replace(/[\\/]+$/, '') : cwd.replace(/\/+$/, '');
  const stack = (root === '' ? [''] : root.split(/[\\/]/));
  for (const part of path.split(/[\\/]/)) {
    if (part === '' || part === '.') continue;
    if (part === '..') {
      // Never above the root (`/` or `C:`).
      if (stack.length > 1) stack.pop();
      continue;
    }
    stack.push(part);
  }
  const joined = stack.join(sep);
  return joined === '' ? '/' : joined;
}

/** Elements whose text is never linked: links already, code blocks (they have Copy/Insert), math, buttons. */
const SKIP = 'a, pre, button, .katex, .math-display, .code-block, textarea, input';

/**
 * Wraps every path in `root`'s text in `<a class="path-link" data-path data-line data-column>`.
 * Idempotent — existing links are skipped — so it can run after every render of a streaming reply.
 * Returns how many links it added.
 */
export function linkifyPaths(root: HTMLElement): number {
  const doc = root.ownerDocument;
  const walker = doc.createTreeWalker(root, 4 /* NodeFilter.SHOW_TEXT */);
  const work: { node: Text; matches: PathMatch[] }[] = [];
  for (let n = walker.nextNode(); n; n = walker.nextNode()) {
    const node = n as Text;
    const parent = node.parentElement;
    if (!parent || parent.closest(SKIP)) continue;
    const text = node.data;
    if (!/[/\\.]/.test(text)) continue;
    const inCode = parent.closest('code') !== null;
    const matches = findPaths(text, inCode);
    if (matches.length > 0) work.push({ node, matches });
  }

  let added = 0;
  for (const { node, matches } of work) {
    const text = node.data;
    const frag = doc.createDocumentFragment();
    let at = 0;
    for (const match of matches) {
      if (match.start > at) frag.appendChild(doc.createTextNode(text.slice(at, match.start)));
      const a = doc.createElement('a');
      a.className = 'path-link';
      a.href = '#';
      a.dataset.path = match.path;
      if (match.line !== undefined) a.dataset.line = String(match.line);
      if (match.column !== undefined) a.dataset.column = String(match.column);
      a.title = `Open ${match.path}`;
      a.textContent = text.slice(match.start, match.end);
      frag.appendChild(a);
      at = match.end;
      added++;
    }
    if (at < text.length) frag.appendChild(doc.createTextNode(text.slice(at)));
    node.replaceWith(frag);
  }
  return added;
}

/** The path a click landed on, if it landed on a {@link linkifyPaths} link. */
export function pathLinkFromEvent(event: Event): { path: string; line?: number; column?: number } | null {
  const target = event.target as Element | null;
  const link = target?.closest?.('a.path-link') as HTMLElement | null;
  const path = link?.dataset.path;
  if (!path) return null;
  const line = link!.dataset.line ? Number(link!.dataset.line) : undefined;
  const column = link!.dataset.column ? Number(link!.dataset.column) : undefined;
  return { path, ...(line !== undefined ? { line } : {}), ...(column !== undefined ? { column } : {}) };
}
