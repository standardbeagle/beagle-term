/**
 * F1 means two things, and which one is decided by the command line it is pressed in.
 *
 * Globally it toggles the keyboard help (`help:toggle`). In the command input with a PowerShell
 * line typed, it asks for that command's help popup again (`CommandInput`, after an Escape hid it,
 * or before the debounce would show it). App's dispatcher runs in the capture phase, so it saw F1
 * first and opened the keyboard help instead — the command help could never be brought back.
 * An EMPTY line (or a slash command, which the dropdown describes) keeps the keyboard help: that
 * is what the idle input's "F1 help" hint promises.
 */
export function commandInputTakesF1(event: Pick<KeyboardEvent, 'key' | 'ctrlKey' | 'altKey' | 'shiftKey' | 'metaKey' | 'target'>): boolean {
  if (event.key !== 'F1' || event.ctrlKey || event.altKey || event.shiftKey || event.metaKey) return false;
  const target = event.target as (Element & { value?: unknown }) | null;
  if (!target || typeof target.closest !== 'function' || !target.closest('.command-input')) return false;
  if (typeof target.value !== 'string') return false;
  const line = target.value.trimStart();
  return line.length > 0 && !line.startsWith('/');
}
