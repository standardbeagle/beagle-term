/**
 * The click side of rendered markdown — the code-block toolbar's Copy / Insert buttons.
 *
 * Separate from `markdown.ts` so a chat can wire its click handler without importing the
 * renderer (marked + KaTeX + DOMPurify), which is loaded lazily.
 */

/** Decode base64-encoded code from a data attribute. */
export function decodeCode(encoded: string): string {
  return decodeURIComponent(escape(atob(encoded)));
}

/**
 * Handle click events delegated from a markdown-rendered container.
 * Attach this as an onclick handler on the container element.
 * Returns the action and code if a code-block button was clicked.
 */
export function handleMarkdownClick(
  event: MouseEvent,
): { action: 'copy' | 'insert'; code: string } | null {
  const target = event.target as HTMLElement;
  if (!target.classList.contains('code-btn')) return null;

  const action = target.dataset.action as 'copy' | 'insert' | undefined;
  const encoded = target.dataset.code;
  if (!action || !encoded) return null;

  return { action, code: decodeCode(encoded) };
}
