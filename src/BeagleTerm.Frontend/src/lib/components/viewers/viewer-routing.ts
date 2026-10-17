import { detectFormat } from './tree-format';

export type ViewerKind = 'tree' | 'iframe' | 'external';

/**
 * Determine the viewer for a file based on backend viewerType, MIME type, and path.
 *
 * - "text" with .json/.yaml/.xml extensions -> TreeViewer (structured data)
 * - "text", "image", "media", "pdf" -> iframe (browser renders natively)
 * - "binary" or unknown -> external (OS shell fallback)
 */
export function resolveViewer(viewerType: string, mimeType: string, filePath: string): ViewerKind {
  if (viewerType === 'text') {
    const treeFormat = detectFormat(filePath);
    if (treeFormat !== null) return 'tree';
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
