/**
 * The leader menu's command tree (docs/features/leader-key.md): every command the old Ctrl+B map and the
 * palette offered, grouped. This file says WHAT is in the tree and how often each command is expected
 * to be used before the user has used any; WHICH key each gets is decided by assign.ts from the real
 * counts (usage.svelte.ts) and kept once learned.
 *
 * The acts themselves belong to the window (App.svelte `runLeaderAction`): an id here is an action of
 * keybindings.svelte.ts where one exists, so a chord, the palette and the leader run the same code.
 *
 * Pure data. Contributed groups (registered UI actions) join through `contributeLeaderGroup`.
 */

export type LeaderGroupId = 'pane' | 'desktop' | 'terminal' | 'agents' | 'files' | 'view' | 'code' | 'system' | (string & {});

export interface LeaderLeafSpec {
  /** The action id (`pane:split`). Unique across the whole tree. */
  id: string;
  /** Short, imperative: what the menu prints. */
  label: string;
  /** One line more, for the cheat sheet and the help. */
  detail?: string;
  /** Characters that would make a good key, best first (`split` → s). A tiebreak only. */
  mnemonic: string;
  /** Expected uses per hundred commands before the user has used any: the seed of the ranking. */
  seed: number;
  /** Asks before it acts (it ends work). */
  confirm?: boolean;
  /** A contributed command's own act. A built-in one has none: the window runs it by id. */
  run?: () => void;
}

export interface LeaderGroupSpec {
  id: LeaderGroupId;
  /** The `+group` label. */
  label: string;
  mnemonic: string;
  items: LeaderLeafSpec[];
  /** Fixed, non-selector keys shown at the foot of this level (arrows, digits). Never reassigned. */
  fixed?: FixedKey[];
}

/** A key outside the selector set whose meaning never moves: arrows for panes, digits for desktops. */
export interface FixedKey {
  /** `KeyboardEvent.key` it matches. */
  key: string;
  /** How it is printed. */
  glyph: string;
  id: string;
  label: string;
}

const ARROWS: FixedKey[] = [
  { key: 'ArrowLeft', glyph: '←', id: 'pane:focus-left', label: 'Pane left' },
  { key: 'ArrowDown', glyph: '↓', id: 'pane:focus-down', label: 'Pane below' },
  { key: 'ArrowUp', glyph: '↑', id: 'pane:focus-up', label: 'Pane above' },
  { key: 'ArrowRight', glyph: '→', id: 'pane:focus-right', label: 'Pane right' },
];

const DIGITS: FixedKey[] = Array.from({ length: 9 }, (_, i) => ({
  key: String(i + 1), glyph: String(i + 1), id: `desktop:switch-${i}`, label: `Desktop ${i + 1}`,
}));

/** The root's own fixed keys: panes by arrow, desktops by digit, Space for the app menu, `?` for the cheat sheet. */
export const ROOT_FIXED: readonly FixedKey[] = [
  ...ARROWS,
  ...DIGITS,
  { key: ' ', glyph: 'Space', id: 'app:menu', label: 'App menu' },
  { key: '?', glyph: '?', id: 'leader:cheatsheet', label: 'Key sheet' },
];

/**
 * The built-in groups. Seeds are a reasoned ranking (spec: new terminal, split, switch pane or desktop,
 * close, palette, search, dock, agents, files, settings…), as expected uses per hundred commands.
 */
export const LEADER_GROUPS: readonly LeaderGroupSpec[] = [
  {
    id: 'pane', label: 'pane', mnemonic: 'pw',
    fixed: ARROWS,
    items: [
      { id: 'pane:split', label: 'Split pane', detail: 'Show the next terminal beside this one (again to close)', mnemonic: 'sv', seed: 90 },
      { id: 'pane:zoom', label: 'Zoom pane', detail: 'Fullscreen the pane, or the live terminal block', mnemonic: 'zf', seed: 45 },
      { id: 'process:close', label: 'Close pane', detail: 'Close the pane in front (asks when it ends running work)', mnemonic: 'cx', seed: 60 },
      { id: 'dock:send', label: 'Dock this pane', detail: 'The terminal you are using, else the one in front', mnemonic: 'do', seed: 55 },
      { id: 'dock:focus', label: 'Go to the dock', detail: 'Select the most recently docked process', mnemonic: 'ei', seed: 30 },
      { id: 'console:move', label: 'Move out of console', detail: 'Move the focused terminal out of the console (or back)', mnemonic: 'mo', seed: 10 },
      { id: 'console:undo-move', label: 'Undo move', detail: 'Undo the last move out of the console (for 10 s)', mnemonic: 'uz', seed: 6 },
      { id: 'console:running', label: 'Running from console', detail: 'What this console started: here, docked, moved', mnemonic: 'rg', seed: 6 },
      { id: 'shelf:jump', label: 'Pane corner', detail: 'What needs you, the undo offer, the live list', mnemonic: 'lj', seed: 2 },
    ],
  },
  {
    id: 'desktop', label: 'desktop', mnemonic: 'd',
    fixed: DIGITS,
    items: [
      { id: 'desktop:next', label: 'Next desktop', mnemonic: 'nj', seed: 75 },
      { id: 'desktop:prev', label: 'Previous desktop', mnemonic: 'pk', seed: 65 },
      { id: 'desktop:new', label: 'New desktop', mnemonic: 'nc', seed: 45 },
      { id: 'desktop:overview', label: 'Overview', detail: 'Every desktop at a glance', mnemonic: 'ov', seed: 20 },
      { id: 'desktop:close', label: 'Close desktop', detail: 'Detach it: its work keeps running, listed in the sidebar', mnemonic: 'cw', seed: 15 },
      { id: 'desktop:shutdown', label: 'Shut down desktop', detail: 'Ends everything running on it (asks first)', mnemonic: 'sq', seed: 3, confirm: true },
      { id: 'desktop:kill-all', label: 'Kill all processes', detail: 'Ends every process on this desktop (asks first)', mnemonic: 'kx', seed: 2, confirm: true },
    ],
  },
  {
    id: 'terminal', label: 'terminal', mnemonic: 'tc',
    items: [
      { id: 'process:new', label: 'New terminal', detail: 'A terminal pane beside the console', mnemonic: 'nt', seed: 100 },
      { id: 'command:focus', label: 'Command input', detail: 'Put the keyboard in the command input', mnemonic: 'ci', seed: 30 },
      { id: 'console:target', label: 'Run on…', detail: 'Change the machine or shell the next command runs on', mnemonic: 'rm', seed: 22 },
      { id: 'process:picker', label: 'Process picker', mnemonic: 'pl', seed: 18 },
      { id: 'process:kill', label: 'Kill the front process', detail: 'Ends what it runs (asks first)', mnemonic: 'kx', seed: 8, confirm: true },
    ],
  },
  {
    id: 'agents', label: 'agents', mnemonic: 'a',
    items: [
      { id: 'goto:blocked', label: 'What needs me', detail: 'The next thing waiting on you, in Inbox order', mnemonic: 'nw', seed: 55 },
      { id: 'agent:claude', label: 'New Claude terminal', detail: 'claude in a terminal pane beside the console', mnemonic: 'ca', seed: 40 },
      { id: 'questions:open', label: 'Questions', detail: 'The questions waiting on you', mnemonic: 'qa', seed: 35 },
    ],
  },
  {
    id: 'files', label: 'files', mnemonic: 'f',
    items: [
      { id: 'files:tree', label: 'File tree', detail: 'Show or hide the file tree', mnemonic: 'tf', seed: 35 },
      { id: 'files:ports', label: 'Ports', detail: 'Forwarded and listening ports', mnemonic: 'p', seed: 12 },
      { id: 'files:env', label: 'Environment', detail: 'Environment variables of the session', mnemonic: 'ev', seed: 6 },
      { id: 'files:modules', label: 'Modules', detail: 'PowerShell modules of the session', mnemonic: 'm', seed: 5 },
    ],
  },
  {
    id: 'view', label: 'view', mnemonic: 'v',
    items: [
      { id: 'goto:open', label: 'Go to / search', detail: 'Every terminal, command and code search (the palette)', mnemonic: 'g/', seed: 70 },
      { id: 'sidebar:toggle-collapse', label: 'Fold sidebar', detail: 'Collapse or expand the rail', mnemonic: 'sb', seed: 18 },
      { id: 'rail:focus-toggle', label: 'Focus sidebar', detail: 'Move the keyboard to the rail and back', mnemonic: 'r', seed: 18 },
      { id: 'build:open', label: 'Build status', detail: 'This build and its updates', mnemonic: 'b', seed: 4 },
      { id: 'assist:xray', label: 'Pipeline X-ray', detail: 'Turn it on or off', mnemonic: 'x', seed: 3 },
    ],
  },
  {
    id: 'code', label: 'code', mnemonic: 'c',
    items: [
      { id: 'code:checks', label: 'Checks', detail: 'Build, test and lint results in this project', mnemonic: 'kc', seed: 12 },
      { id: 'code:summary', label: 'Code summary', detail: 'Languages, size and entry points of this project', mnemonic: 's', seed: 6 },
      { id: 'code:modules', label: 'Module map', detail: 'The module dependency graph of this project', mnemonic: 'm', seed: 4 },
    ],
  },
  {
    id: 'system', label: 'system', mnemonic: 's',
    items: [
      { id: 'app:settings', label: 'Settings', mnemonic: 's,', seed: 18 },
      { id: 'leader:cheatsheet', label: 'Key sheet', detail: 'This tree as a printable cheat sheet', mnemonic: 'k?', seed: 10 },
      { id: 'help:toggle', label: 'Keyboard shortcuts', mnemonic: 'h', seed: 10 },
      { id: 'leader:reoptimize', label: 'Re-optimize my keys', detail: 'Proposes keys from what you use most, and shows the changes first', mnemonic: 'o', seed: 3 },
      { id: 'plugins:open', label: 'Plugins', mnemonic: 'p', seed: 4 },
      { id: 'app:report', label: 'Report a problem', mnemonic: 'r', seed: 2 },
      { id: 'app:feedback', label: 'Send feedback', mnemonic: 'fb', seed: 2 },
      { id: 'app:docs', label: 'Online docs', detail: 'Opens in your browser', mnemonic: 'do', seed: 3 },
      { id: 'assist:tour', label: 'PowerShell tour', mnemonic: 't', seed: 1 },
      { id: 'app:reload', label: 'Reload window', mnemonic: 'lw', seed: 5 },
      { id: 'app:exit', label: 'Exit', detail: 'Close the window; sessions keep running', mnemonic: 'xq', seed: 3 },
      { id: 'app:close-all', label: 'Close all', detail: 'Stop everything, the local daemon too (asks first)', mnemonic: 'ca', seed: 1, confirm: true },
    ],
  },
];

// ---------------------------------------------------------------------------
// Contributed commands (features that add their own, registered UI actions)
// ---------------------------------------------------------------------------

const contributed = new Set<LeaderGroupSpec>();
const listeners = new Set<() => void>();

/**
 * Commands from outside the built-in tree, each with its own `run`: a feature that is not the
 * core's (its `components/<feature>/leader-entry.ts`, which App.svelte collects without naming it),
 * and the registered UI actions (`bctl action register`) once they land in the window. A built-in
 * group's id adds to that group; another id makes a group. Returns their removal. An id already in
 * the tree is dropped: the built-in, then the first contribution, wins.
 */
export function contributeLeaderGroup(group: LeaderGroupSpec): () => void {
  contributed.add(group);
  for (const l of listeners) l();
  return () => {
    if (contributed.delete(group)) for (const l of listeners) l();
  };
}

export function onLeaderGroupsChange(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

/** The built-in groups with what was contributed. */
export function leaderGroups(): LeaderGroupSpec[] {
  const ids = new Set(LEADER_GROUPS.flatMap((g) => g.items.map((i) => i.id)));
  const groups = new Map(LEADER_GROUPS.map((g) => [g.id, g]));
  for (const g of contributed) {
    const items = g.items.filter((i) => !ids.has(i.id));
    for (const i of items) ids.add(i.id);
    if (!items.length) continue;
    const have = groups.get(g.id);
    groups.set(g.id, have ? { ...have, items: [...have.items, ...items] } : { ...g, items });
  }
  return [...groups.values()];
}

/** The contributed command of this id, if it is one. */
export function contributedRun(id: string): (() => void) | null {
  for (const g of contributed) {
    const item = g.items.find((i) => i.id === id);
    if (item?.run) return item.run;
  }
  return null;
}

/** Every leaf id the tree knows (for the usage counter's closed list). */
export function leaderLeafIds(groups: readonly LeaderGroupSpec[] = leaderGroups()): Set<string> {
  const ids = new Set<string>();
  for (const g of groups) for (const i of g.items) ids.add(i.id);
  for (const f of ROOT_FIXED) ids.add(f.id);
  return ids;
}
