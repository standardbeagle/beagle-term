import { detectFormat } from './tree-format';

export type ViewerKind = 'tree' | 'markdown' | 'iframe' | 'external';

/** A Markdown document by its name: `.md` / `.markdown`. */
export function isMarkdownPath(filePath: string): boolean {
  return /\.(md|markdown)$/i.test(filePath);
}

/**
 * Determine the viewer for a file based on backend viewerType, MIME type, and path.
 *
 * - "text" with .json/.yaml/.xml extensions -> TreeViewer (structured data)
 * - "text" with .md/.markdown -> MarkdownViewer (rendered, with a raw toggle)
 * - "text", "image", "media", "pdf" -> iframe (browser renders natively)
 * - "binary" or unknown -> external (OS shell fallback)
 */
export function resolveViewer(viewerType: string, mimeType: string, filePath: string): ViewerKind {
  if (viewerType === 'text') {
    const treeFormat = detectFormat(filePath);
    if (treeFormat !== null) return 'tree';
    if (isMarkdownPath(filePath) || mimeType === 'text/markdown') return 'markdown';
    return 'iframe';
  }
  if (viewerType === 'image') return 'iframe';
  if (viewerType === 'media') {
    if (mimeType.startsWith('video/') || mimeType.startsWith('audio/')) return 'iframe';
    return 'external';
  }
  if (viewerType === 'pdf') return 'iframe';
  return 'external';
}

/**
 * The `sandbox` attribute for the iframe viewer.
 *
 * Previews are untrusted file content served from the app's own origin, so the empty sandbox is
 * the point: no scripts and an opaque origin. `allow-scripts` + `allow-same-origin` together is
 * NOT a sandbox at all — the framed page can reach into the parent, strip the attribute and run
 * as the app (which holds the backend socket and every session). No viewer kind needs script:
 * text, images (SVG included), and audio/video render natively.
 *
 * The one exception is PDF: Chromium's built-in viewer will not load inside a sandboxed frame.
 * A PDF is served as application/pdf with `nosniff`, so it never parses as HTML and gains no
 * script access to the app origin. Returning undefined omits the attribute.
 */
export function iframeSandbox(filePath: string): string | undefined {
  return /\.pdf$/i.test(filePath) ? undefined : '';
}

/**
 * Build the session-file URL for the iframe viewer.
 */
export function buildSessionFileUrl(filePath: string, sessionId: string | null | undefined): string {
  const params = new URLSearchParams({ path: filePath });
  if (sessionId) {
    params.set('session', sessionId);
  }
  return `/session-file?${params.toString()}`;
}

/**
 * The URL an asset at `absolutePath` on the document's host loads from.
 *
 * `documentFileUrl` is the backend's loopback URL for the document itself (`view:info`'s
 * `fileUrl`): the same server, token and session, so only its `path` changes. Without one, the
 * page route — which in the packaged app is answered on the window's thread, so it is the fallback.
 */
export function assetFileUrl(
  absolutePath: string, sessionId: string | null | undefined, documentFileUrl?: string | null
): string {
  if (documentFileUrl) {
    try {
      const url = new URL(documentFileUrl);
      url.searchParams.set('path', absolutePath);
      return url.toString();
    } catch {
      // Not an absolute URL: fall through to the page route.
    }
  }
  return buildSessionFileUrl(absolutePath, sessionId);
}

/** Where a link in a rendered document goes. */
export type DocumentLink =
  /** An http(s) URL: never navigates the app window; opened in a browser panel instead. */
  | { kind: 'external'; url: string }
  /** `#heading` within the same document. */
  | { kind: 'fragment'; id: string }
  /** Another file on the document's host, resolved against the document's own directory. */
  | { kind: 'file'; path: string; fragment: string | null }
  /** Anything else (`mailto:`, `javascript:`, `file:`, `//host`): shown, never followed. */
  | { kind: 'inert'; url: string };

const SCHEME = /^([a-z][a-z0-9+.-]*):/i;
const DRIVE = /^[a-z]:[\\/]/i;

/** True for a path that names its file without a base: POSIX `/…`, `\\server\…`, or `C:\…`. */
function isAbsolutePath(path: string): boolean {
  return path.startsWith('/') || path.startsWith('\\') || DRIVE.test(path);
}

/**
 * Joins `relative` onto the directory of `documentPath` and normalises `.` / `..` away, in the
 * document's own separator style. Document-relative, like a browser resolving a link against the
 * page — this is NOT cwd joining: the base is the file being read, wherever the session has gone
 * since. `..` is folded here because the host refuses a path that still carries one.
 */
export function resolveAgainstDocument(relative: string, documentPath: string): string {
  const windows = DRIVE.test(documentPath) || (documentPath.includes('\\') && !documentPath.includes('/'));
  const sep = windows ? '\\' : '/';
  const absolute = isAbsolutePath(relative);
  const base = absolute ? '' : documentPath.replace(/[\\/][^\\/]*$/, '');
  const joined = absolute ? relative : `${base}${sep}${relative}`;
  const parts = joined.split(/[\\/]+/);
  // The root: '' for POSIX '/', 'C:' for a drive. A UNC prefix keeps its leading separators.
  const unc = joined.startsWith('\\\\') || joined.startsWith('//');
  const root = parts.shift() ?? '';
  const out: string[] = [];
  for (const part of parts) {
    if (part === '' || part === '.') continue;
    if (part === '..') { out.pop(); continue; }
    out.push(part);
  }
  if (unc) return `${sep}${sep}${out.join(sep)}`;
  return `${root}${sep}${out.join(sep)}`;
}

function decode(text: string): string {
  try { return decodeURIComponent(text); } catch { return text; }
}

/** Classifies a link's `href` from a document at `documentPath` on the session's host. */
export function resolveDocumentLink(href: string, documentPath: string): DocumentLink {
  const raw = href.trim();
  if (!raw) return { kind: 'inert', url: href };
  if (raw.startsWith('#')) return { kind: 'fragment', id: decode(raw.slice(1)) };
  if (raw.startsWith('//')) return { kind: 'inert', url: raw };
  const scheme = SCHEME.exec(raw)?.[1]?.toLowerCase();
  if (scheme && !DRIVE.test(raw)) {
    return scheme === 'http' || scheme === 'https' ? { kind: 'external', url: raw } : { kind: 'inert', url: raw };
  }
  const hash = raw.indexOf('#');
  const withoutHash = hash >= 0 ? raw.slice(0, hash) : raw;
  const fragment = hash >= 0 ? decode(raw.slice(hash + 1)) || null : null;
  const query = withoutHash.indexOf('?');
  const target = decode(query >= 0 ? withoutHash.slice(0, query) : withoutHash);
  if (!target) return fragment ? { kind: 'fragment', id: fragment } : { kind: 'inert', url: raw };
  return { kind: 'file', path: resolveAgainstDocument(target, documentPath), fragment };
}

/**
 * What an image `src` in a document loads: a `data:` image as it is, a path on the document's
 * host through the session file URL, and nothing else — a remote image is a request to a third
 * party every time the document is opened (a tracking pixel at best), so it is not fetched.
 */
export function resolveDocumentImage(
  src: string, documentPath: string, sessionId: string | null | undefined, documentFileUrl?: string | null
): string | null {
  const raw = src.trim();
  if (!raw) return null;
  if (/^data:image\//i.test(raw)) return raw;
  const link = resolveDocumentLink(raw, documentPath);
  return link.kind === 'file' ? assetFileUrl(link.path, sessionId, documentFileUrl) : null;
}
