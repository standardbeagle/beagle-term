/**
 * Terminal (PTY) preferences, contributed to Settings → "Commands & widgets".
 *
 * Imported eagerly (App.svelte) so the setting is listed before the first terminal opens — the
 * terminal code itself loads lazily with xterm.
 */
import { contributePreference } from '$lib/stores/preferences.svelte';
import type { ShiftEnterMode } from '$lib/utils/terminal-shift-enter';

export const terminalShiftEnter = contributePreference({
  id: 'terminal.shiftEnter',
  section: 'Terminal',
  title: 'Shift+Enter',
  description:
    'What Shift+Enter sends to the program in a terminal. "New line" sends Alt+Enter (ESC CR), ' +
    'which Claude Code and similar line editors read as a line break instead of a submit — the ' +
    'same binding Claude Code\'s /terminal-setup installs in VS Code. "Enter" sends what Enter ' +
    'sends (a shell such as bash does not treat Alt+Enter as Enter).',
  type: 'enum',
  default: 'newline',
  values: [
    { value: 'newline', label: 'New line', description: 'Send Alt+Enter (ESC CR)' },
    { value: 'enter', label: 'Enter', description: 'Send a carriage return, the same as Enter' },
  ],
});

export function shiftEnterMode(): ShiftEnterMode {
  return terminalShiftEnter.value as ShiftEnterMode;
}
