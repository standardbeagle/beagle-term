import { detectFormat } from './tree-format';

/**
 * - tree     — structured data (JSON / YAML / XML), TreeViewer
 * - markdown — rendered Markdown with a raw toggle, MarkdownViewer
 * - text     — any other text, read through `view:readFile` and drawn by the app (TextViewer)
 * - html     — an HTML page, rendered inert in the sandboxed frame (with a source toggle)
 * - image / video / audio — drawn by the app's own element from the loopback file URL
 * - pdf      — Chromium's PDF viewer in a frame
 * - binary   — no preview: says what the file is and offers what can be done with it
 */
export type ViewerKind = 'tree' | 'markdown' | 'text' | 'html' | 'image' | 'video' | 'audio' | 'pdf' | 'binary';

/** A Markdown document by its name: `.md` / `.markdown`. */
export function isMarkdownPath(filePath: string): boolean {
  return /\.(md|markdown)$/i.test(filePath);
}

/**
 * Determine the viewer for a file from the backend's `viewerType` (the host's answer: by
 * extension, else by sniffing the file's head), its MIME type, and its path.
 *
 * Text never goes through the frame. The frame shows whatever the file server labels the bytes,
 * and a type Chromium will not render (`application/typescript`, `text/csv`, the daemon's
 * `application/octet-stream` for an extension it does not list) is a DOWNLOAD — which the
 * sandbox refuses, leaving an empty pane. That was the blank viewer for most source files.
 */
export function resolveViewer(viewerType: string, mimeType: string, filePath: string): ViewerKind {
  if (viewerType === 'text') {
    const treeFormat = detectFormat(filePath);
    if (treeFormat !== null) return 'tree';
    if (isMarkdownPath(filePath) || mimeType === 'text/markdown') return 'markdown';
    if (mimeType === 'text/html') return 'html';
    return 'text';
  }
  if (viewerType === 'image') return 'image';
  if (viewerType === 'media') {
    if (mimeType.startsWith('video/')) return 'video';
    if (mimeType.startsWith('audio/')) return 'audio';
    return 'binary';
  }
  if (viewerType === 'pdf') return 'pdf';
  return 'binary';
}

/** The kinds the frame draws (and so the kinds that need its URL). */
export function isFramedViewer(kind: ViewerKind): boolean {
  return kind === 'html' || kind === 'pdf';
}

/** The kinds drawn from the file URL by the app's own element. */
export function isMediaViewer(kind: ViewerKind): kind is 'image' | 'video' | 'audio' {
  return kind === 'image' || kind === 'video' || kind === 'audio';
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
