/**
 * F1 and Ctrl+Shift+F each mean two things, and which one is decided by the command line they are pressed in.
 *
 * Globally F1 toggles the keyboard help (`help:toggle`) and Ctrl+Shift+F goes into the dock (`dock:focus`). In the
 * command input with a PowerShell line typed, F1 asks for that command's help popup again (`CommandInput`, after an
 * Escape hid it, or before the debounce would show it) and Ctrl+Shift+F opens the command as a form. App's dispatcher
 * runs in the capture phase, so it saw both keys first: the command help could never be brought back, and the form's
 * shortcut only said "Nothing docked".
 * An EMPTY line (or a slash command, which the dropdown describes) keeps the global meaning: the idle input's
 * "F1 help" hint promises the keyboard help.
 */
export function commandInputTakes(event: Pick<KeyboardEvent, 'key' | 'ctrlKey' | 'altKey' | 'shiftKey' | 'metaKey' | 'target'>): boolean {
  if (event.altKey || event.metaKey) return false;
  const help = event.key === 'F1' && !event.ctrlKey && !event.shiftKey;
  const form = event.key.toLowerCase() === 'f' && event.ctrlKey && event.shiftKey;
  if (!help && !form) return false;
  const target = event.target as (Element & { value?: unknown }) | null;
  if (!target || typeof target.closest !== 'function' || !target.closest('.command-input')) return false;
  if (typeof target.value !== 'string') return false;
  const line = target.value.trimStart();
  return line.length > 0 && !line.startsWith('/');
}
