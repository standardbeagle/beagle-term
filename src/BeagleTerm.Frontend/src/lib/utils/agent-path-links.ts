/**
 * Links in an agent's output: the file paths in it, made clickable (a click opens the file in the viewer, whose Edit
 * button switches to the editor, on the host the agent runs on), beside its web addresses. Every agent chat links
 * through {@link linkifyOutput}; terminals draw theirs on a canvas from the same detectors.
 *
 * Detection of a path is deliberately conservative — a link on something that is not a file is worse than no
 * link — so it takes a token only when its SHAPE says "path":
 *
 *   absolute   `/etc/hosts`, `/srv/app/main.go` (two segments, or one with an extension),
 *              `C:\Users\me\x.txt`, `C:/x/y`, `~/notes.md`
 *   relative   `./run.sh`, `../lib`, `src/lib/foo.ts` (a slash AND a file extension)
 *   bare name  `foo.ts:12` (with a line), or `package.json` when it is inline code
 *
 * and never URLs (`https://…`, `www.…`), version numbers (`1.2.3`), dates (`2026/11/25`), ratios,
 * slash commands (`/claude`) or prose like `and/or`, `Node.js`. A trailing `:line[:col]`, `:from-to` or
 * `(line,col)` is recognised and split off.
 *
 * Pure apart from {@link linkifyOutput} and {@link linkedText}, which only need a DOM.
 */
import { urlsIn } from './link-scan';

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
const LINE_COLON = /:(\d{1,7})(?::(\d{1,7})|-\d{1,7})?$/;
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

/** A web address or a file path in plain text, and where it sits. */
export type TextLink = { start: number; end: number; url: string; path?: undefined } | { start: number; end: number; path: PathMatch; url?: undefined };

/**
 * Every web address (link-scan.ts) and file path in `text`, in order; a path inside an address is part of the
 * address. The one scan behind chat replies, recorded screens and the terminal's list of links.
 */
export function findLinks(text: string, inCode = false): TextLink[] {
  const urls: TextLink[] = [];
  let from = 0;
  for (const url of urlsIn(text)) {
    const start = text.indexOf(url, from);
    if (start < 0) continue;
    from = start + url.length;
    urls.push({ start, end: from, url });
  }
  if (!/[/\\.]/.test(text)) return urls;
  const paths = findPaths(text, inCode)
    .filter((p) => !urls.some((u) => p.start < u.end && p.end > u.start))
    .map((path): TextLink => ({ start: path.start, end: path.end, path }));
  return [...urls, ...paths].sort((a, b) => a.start - b.start);
}

export type PathTarget = Pick<PathMatch, 'path' | 'line' | 'column'>;

/**
 * The file a markdown link's destination names, or null when it is an address (`https:`, `mailto:`, `//host`, `www.`,
 * `localhost:3000`) or a place in the text (`#part`). The author said it is a link, so unlike {@link findPaths} the
 * shape is not questioned. `:12`, `:12:5`, `:12-20`, `(12,5)` and `#L12` become the line; any other `#part` is dropped.
 */
export function fileLinkTarget(href: string): PathTarget | null {
  let written = href.trim();
  const fragment = written.match(/#(?:L(\d{1,7}))?[^#]*$/);
  if (fragment) written = written.slice(0, fragment.index);
  try { written = decodeURIComponent(written); } catch { /* a bare % in a name: as written */ }
  written = written.replace(/^file:\/\/(?:localhost)?(?=\/)/i, '').replace(/^\/(?=[A-Za-z]:[\\/])/, '');

  const suffix = written.match(LINE_PAREN) ?? written.match(LINE_COLON);
  const path = suffix ? written.slice(0, suffix.index) : written;
  if (!path || /^(?:\/\/|www\.|(?:localhost|\d+(?:\.\d+){3})(?:[:/]|$))/i.test(written)) return null;
  if (!/^[A-Za-z]:[\\/]/.test(path) && /^[A-Za-z][A-Za-z0-9+.-]*:/.test(path)) return null;
  if (suffix && !/[./\\]/.test(path)) return null; // `tel:5551234` is a scheme with a number, not a file and its line
  const line = suffix?.[1] ?? fragment?.[1];
  return { path, ...(line ? { line: Number(line) } : {}), ...(suffix?.[2] ? { column: Number(suffix[2]) } : {}) };
}

/** Elements whose text is never linked: links already, code blocks (they have Copy/Insert), math, buttons. */
const SKIP = 'a, pre, button, .katex, .math-display, .code-block, textarea, input';

function asPathLink(a: Element, { path, line, column }: PathTarget): void {
  a.setAttribute('class', 'path-link');
  a.setAttribute('href', '#');
  a.setAttribute('data-path', path);
  if (line !== undefined) a.setAttribute('data-line', String(line));
  if (column !== undefined) a.setAttribute('data-column', String(column));
  a.setAttribute('title', `Open ${path}`);
}

/**
 * Makes the links in an agent's output work, whichever way it wrote them: a link whose destination is a file, and
 * every web address and path in the text, inline code included. A file becomes `<a class="path-link" data-path
 * data-line data-column>`; an address an ordinary `<a href>`, which the window's own handler opens (link-open.svelte.ts).
 * `root` may itself be a `<pre>`: only what is inside it is skipped. Running it again adds nothing.
 */
export function linkifyOutput(root: HTMLElement | DocumentFragment): void {
  const doc = root.ownerDocument;
  for (const a of root.querySelectorAll('a[href]:not(.path-link)')) {
    const file = fileLinkTarget(a.getAttribute('href')!);
    if (file) asPathLink(a, file);
  }

  const walker = doc.createTreeWalker(root, 4 /* NodeFilter.SHOW_TEXT */);
  const work: { node: Text; links: TextLink[] }[] = [];
  for (let n = walker.nextNode(); n; n = walker.nextNode()) {
    const node = n as Text;
    const skipped = node.parentElement?.closest(SKIP);
    if (skipped && skipped !== root && root.contains(skipped)) continue;
    const links = findLinks(node.data, !!node.parentElement?.closest('code'));
    if (links.length > 0) work.push({ node, links });
  }

  for (const { node, links } of work) {
    const text = node.data;
    const frag = doc.createDocumentFragment();
    let at = 0;
    for (const link of links) {
      if (link.start > at) frag.appendChild(doc.createTextNode(text.slice(at, link.start)));
      const a = doc.createElement('a');
      if (link.path) asPathLink(a, link.path);
      else a.setAttribute('href', link.url);
      a.textContent = text.slice(link.start, link.end);
      frag.appendChild(a);
      at = link.end;
    }
    if (at < text.length) frag.appendChild(doc.createTextNode(text.slice(at)));
    node.replaceWith(frag);
  }
}

/**
 * `{@attach linkedText(text)}` on an element with no children: shows plain text with its links. The attachment owns
 * the content; linking a text node Svelte renders would leave Svelte updating a node that is no longer on the page.
 */
export function linkedText(text: string): (el: HTMLElement) => void {
  return (el) => {
    el.textContent = text;
    linkifyOutput(el);
  };
}

/**
 * The path link an event is on, if it is on one. `cwd` is the folder its text was printed in, where the element
 * around it says so (`data-cwd`, a terminal's recorded screen); otherwise it is the agent's.
 */
export function pathLinkFromEvent(event: Event): (PathTarget & { cwd?: string; el: HTMLElement }) | null {
  const target = event.target as Element | null;
  const el = target?.closest?.('a.path-link') as HTMLElement | null;
  const path = el?.dataset.path;
  if (!el || !path) return null;
  const cwd = el.closest<HTMLElement>('[data-cwd]')?.dataset.cwd;
  const { line, column } = el.dataset;
  return { path, el, ...(line ? { line: Number(line) } : {}), ...(column ? { column: Number(column) } : {}), ...(cwd ? { cwd } : {}) };
}
