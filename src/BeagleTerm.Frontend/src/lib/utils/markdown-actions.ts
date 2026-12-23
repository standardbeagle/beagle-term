/**
 * The click side of rendered markdown — the code-block toolbar's Copy / Insert buttons.
 *
 * Separate from `markdown.ts` so a chat can wire its click handler without importing the
 * renderer (marked + KaTeX + DOMPurify), which is loaded lazily.
 */
import { copyText } from './terminal-copy';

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

/** How long a Copy button says what became of the copy before it reads "Copy" again. */
const COPY_SAID_MS = 1500;

/**
 * The whole click handler of rendered markdown whose only code-block button is Copy: puts the
 * block's code on the clipboard and says so on the button ("Copied" or "Copy failed").
 * `handleMarkdownClick` alone only reads the click; a container that ignores its result has a
 * Copy button that does nothing.
 */
export async function copyClickedCode(
  event: MouseEvent,
  copy: (text: string) => Promise<boolean> = copyText,
): Promise<void> {
  const clicked = handleMarkdownClick(event);
  if (clicked?.action !== 'copy') return;
  const button = event.target as HTMLElement;
  const said = (await copy(clicked.code)) ? 'Copied' : 'Copy failed';
  button.textContent = said;
  setTimeout(() => { button.textContent = 'Copy'; }, COPY_SAID_MS);
}
