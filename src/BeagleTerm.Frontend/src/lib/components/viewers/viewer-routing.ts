import { detectFormat } from './tree-utils';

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
 * Build the session-file URL for the iframe viewer.
 */
export function buildSessionFileUrl(filePath: string, sessionId: string | null | undefined): string {
  const params = new URLSearchParams({ path: filePath });
  if (sessionId) {
    params.set('session', sessionId);
  }
  return `/session-file?${params.toString()}`;
}
