/**
 * The ways of leaving the window, in one list: the app menu (≡, app-menu.ts) and Go to (Ctrl+Alt+G) both
 * read it, so a name, a description or a confirmation is written once. The acts themselves belong to
 * the host that owns the window (App: `app:exit`, `app:closeAll`, a reload).
 */
export type PowerActionId = 'reload' | 'exit' | 'close-all';

export interface PowerAction {
  id: PowerActionId;
  label: string;
  /** One line: what it does, and what keeps running. */
  description: string;
  testId: string;
  /** Asked before it runs; set only on an act that ends work. */
  confirm?: string;
}

export const POWER_ACTIONS: readonly PowerAction[] = [
  {
    id: 'reload',
    label: 'Reload the window',
    description: 'reattach to everything; nothing stops',
    testId: 'app-reload'
  },
  {
    id: 'exit',
    label: 'Exit',
    description: 'close the window; sessions keep running in the background server',
    testId: 'app-exit'
  },
  {
    id: 'close-all',
    label: 'Close all',
    description: 'stop every session and the background server, then exit',
    testId: 'app-close-all',
    confirm: 'Stop every session and the background server, then exit?\n\nRunning commands and terminals will end.'
  }
];
