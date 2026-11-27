/**
 * Copying a terminal's selection.
 *
 * Two things made it flaky. Plain Ctrl+C was always the program's: with text selected it sent ^C,
 * so copying a one-time code from `gh auth login` cancelled the sign-in instead — and only
 * Ctrl+Shift+C or Ctrl+Insert copied, so the same gesture worked in one terminal (Windows
 * Terminal, VS Code) and killed the program here. Now Ctrl+C with a selection copies and clears
 * it, as those terminals do; with nothing selected it is still ^C, so an interrupt is never lost
 * to a stale highlight (the selection is cleared on every copy).
 *
 * And `navigator.clipboard.writeText` can reject — the document not focused at that instant, a
 * WebView permission state — and the rejection was only logged, so the copy silently did nothing.
 * It now falls back to a hidden-textarea `execCommand('copy')`, which a key press is enough
 * user activation for.
 */

/** Plain Ctrl+C (no Shift/Alt/Meta) on key down: a copy when the terminal has a selection. */
export function isSelectionCopyKey(event: Pick<KeyboardEvent, 'type' | 'key' | 'ctrlKey' | 'shiftKey' | 'altKey' | 'metaKey'>): boolean {
  return event.type === 'keydown' && event.ctrlKey && !event.shiftKey && !event.altKey && !event.metaKey &&
    (event.key === 'c' || event.key === 'C');
}

export interface CopyDeps {
  writeText?: (text: string) => Promise<void>;
  /** The legacy copy: true when the browser reports it copied. */
  execCopy?: (text: string) => boolean;
}

function execCommandCopy(text: string): boolean {
  if (typeof document === 'undefined') return false;
  const restore = document.activeElement instanceof HTMLElement ? document.activeElement : null;
  const area = document.createElement('textarea');
  area.value = text;
  area.setAttribute('readonly', '');
  area.style.position = 'fixed';
  area.style.opacity = '0';
  area.style.pointerEvents = 'none';
  document.body.appendChild(area);
  try {
    area.select();
    return document.execCommand('copy');
  } catch {
    return false;
  } finally {
    area.remove();
    restore?.focus();
  }
}

const defaultDeps = (): CopyDeps => ({
  writeText: typeof navigator !== 'undefined' && navigator.clipboard?.writeText
    ? (text) => navigator.clipboard.writeText(text)
    : undefined,
  execCopy: execCommandCopy
});

/** Puts `text` on the clipboard; false only when both ways failed. */
export async function copyText(text: string, deps: CopyDeps = defaultDeps()): Promise<boolean> {
  if (deps.writeText) {
    try {
      await deps.writeText(text);
      return true;
    } catch (err) {
      console.warn('[pty] clipboard write refused, trying the legacy copy', err);
    }
  }
  return deps.execCopy?.(text) ?? false;
}
