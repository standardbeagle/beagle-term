/**
 * Declarative keyboard command mapping for BeagleTerm.
 *
 * All bindings live in the {@link KEYMAP} config below — a single source of
 * truth grouped by *context*. Nothing hand-parses key combos anymore; an event
 * is normalised into a canonical signature (e.g. `cs:tab` = Ctrl+Shift+Tab) and
 * looked up in the active context's table.
 *
 * Contexts:
 *  - `global` — desktop/process management, dispatched from the window-level
 *    handler in App.svelte. Organised in three tiers for the help overlay:
 *      Tier 1: Ctrl        — Desktop management
 *      Tier 2: Shift+Alt   — Process management
 *      Tier 3: Ctrl+Alt    — Advanced
 *  - `tree` — directory-tree / object-navigator keyboard navigation, dispatched
 *    locally by ObjectTable. Bare keys (arrows, Enter, Home/End) so they never
 *    collide with the modifier-driven global tier.
 *  - `git` — a focused git status panel (GitStatusWidget). Bare keys, and never while a text
 *    field inside the panel has focus (the commit message, a branch name), so typing is typing.
 *  - `prefix` — the one key after the prefix (Ctrl+B by default; prefix-key.svelte.ts). Read
 *    first, before every other context, and inside a focused terminal too.
 *  - `dock` — a focused dock card (Ctrl+Shift+F puts the keyboard there): arrows walk the cards,
 *    Enter brings one back, Delete shuts it down, Esc returns. Dispatched by DockSidebar.
 *  - `rail` — the left rail's trees (spec v11 §5.1). Consulted FIRST while focus is on a rail
 *    row: App.svelte's capture listener yields to it, so a destructive global key (Ctrl+W) acts
 *    on the focused row's own type or does nothing — never on "the active desktop".
 *
 * To add or rebind a command: edit {@link KEYMAP}. The matcher, the help
 * overlay, and any consumer pick it up automatically.
 */

// ---------------------------------------------------------------------------
// Action vocabularies
// ---------------------------------------------------------------------------

export type KeybindingAction =
  // Tier 1: Ctrl — Desktop management
  | 'desktop:new'
  | 'desktop:close'
  | 'desktop:prev'
  | 'desktop:next'
  | 'desktop:cycle-next'
  | 'desktop:cycle-prev'
  | `desktop:switch-${number}`
  // Tier 2: Shift+Alt — Process management
  | 'dock:send'
  | 'dock:focus'
  | 'process:new'
  | 'process:kill'
  | 'process:picker'
  // Tier 3: Ctrl+Alt — Advanced
  | 'desktop:overview'
  | 'goto:open'
  | 'goto:blocked'
  | 'questions:open'
  | 'shelf:jump'
  | 'console:target'
  | 'console:undo-move'
  | 'console:move'
  | `console:machine-${number}`
  | 'pane:split'
  | 'pane:next-tab'
  | 'desktop:kill-all'
  // Sidebar (prefix b; Ctrl+B is the prefix key now)
  | 'sidebar:toggle-collapse'
  | 'rail:focus-toggle'
  // Command input
  | 'command:focus'
  // General
  | 'app:settings'
  | 'help:toggle';

/** Moving through the command history blocks (context: `blocks`). */
export type BlockAction =
  | 'block:enter'
  | 'block:prev'
  | 'block:next'
  | 'block:first'
  | 'block:last'
  | 'block:prev-live'
  | 'block:next-live'
  | 'block:toggle'
  | 'block:stop'
  | 'block:dock'
  | 'block:fullscreen'
  | 'block:exit'
  | 'block:help';

/** Tree / object-navigator navigation actions (context: `tree`). */
export type TreeAction =
  | 'tree:next'
  | 'tree:prev'
  | 'tree:first'
  | 'tree:last'
  | 'tree:expand'
  | 'tree:collapse'
  | 'tree:activate'
  | 'tree:info'
  | 'tree:menu';

/**
 * The rail's row keys (context: `rail`). Rule 1 (§5.1): each acts on the focused row's own type
 * or does nothing; `rail:consume` is a key the rail swallows so it cannot fall through to a
 * global binding (Ctrl+arrows would otherwise switch desktops from inside the rail).
 */
export type RailAction =
  | 'rail:next'
  | 'rail:prev'
  | 'rail:first'
  | 'rail:last'
  | 'rail:expand'
  | 'rail:collapse'
  | 'rail:open'
  | 'rail:open-stay'
  | 'rail:toggle'
  | 'rail:close'
  | 'rail:rename'
  | 'rail:move-up'
  | 'rail:move-down'
  | 'rail:undo'
  | 'rail:menu'
  | 'rail:leave'
  | 'rail:filter'
  | 'rail:consume';

/** A focused git status panel's keys (context: `git`). */
export type GitAction =
  | 'git:tab-changes'
  | 'git:tab-log'
  | 'git:tab-branches'
  | 'git:tab-stash'
  | 'git:tab-tags'
  | 'git:tab-reflog'
  | 'git:refresh'
  | 'git:fetch'
  | 'git:pull'
  | 'git:push'
  | 'git:stage-all'
  | 'git:unstage-all'
  | 'git:commit'
  | 'git:stash'
  | 'git:new-branch';

/**
 * A focused dock card's keys (context: `dock`). Entered with Ctrl+Shift+F; acts on the active
 * desktop's dock only (the dock is per desktop).
 */
export type DockAction =
  | 'dock:next'
  | 'dock:prev'
  | 'dock:first'
  | 'dock:last'
  | 'dock:undock'
  | 'dock:shutdown'
  | 'dock:leave';

/**
 * What the key after the prefix (Ctrl+B by default, prefix-key.svelte.ts) does (context:
 * `prefix`). Mostly the global actions, reused — the prefix is a second way to reach them that
 * also works inside a focused terminal. The rest have no direct chord.
 */
export type PrefixAction =
  | KeybindingAction
  | 'pane:focus-left'
  | 'pane:focus-right'
  | 'pane:focus-up'
  | 'pane:focus-down'
  | 'pane:zoom'
  | 'prefix:help';

export type KeyContext = 'global' | 'tree' | 'blocks' | 'rail' | 'git' | 'dock' | 'prefix';

export interface KeyBinding<A = KeybindingAction | TreeAction | BlockAction | RailAction | GitAction | DockAction | PrefixAction> {
  /** Human-readable combo, e.g. `Ctrl+Shift+Tab`. Also the parsed source. */
  keys: string;
  action: A;
  description: string;
  context: KeyContext;
  /** Help-overlay grouping for the `global` context (4 = unmodified general keys). */
  tier?: 1 | 2 | 3 | 4;
  /** A prefix command that asks before it acts (x: kill). */
  confirm?: boolean;
}

// ---------------------------------------------------------------------------
// The config — single source of truth
// ---------------------------------------------------------------------------

const GLOBAL_BINDINGS: KeyBinding<KeybindingAction>[] = [
  // Tier 1: Ctrl
  { keys: 'Ctrl+T', action: 'desktop:new', description: 'New desktop', context: 'global', tier: 1 },
  { keys: 'Ctrl+W', action: 'desktop:close', description: 'Close desktop', context: 'global', tier: 1 },
  { keys: 'Ctrl+Left', action: 'desktop:prev', description: 'Previous desktop', context: 'global', tier: 1 },
  { keys: 'Ctrl+Right', action: 'desktop:next', description: 'Next desktop', context: 'global', tier: 1 },
  { keys: 'Ctrl+Up', action: 'desktop:prev', description: 'Previous desktop', context: 'global', tier: 1 },
  { keys: 'Ctrl+Down', action: 'desktop:next', description: 'Next desktop', context: 'global', tier: 1 },
  { keys: 'Ctrl+Shift+N', action: 'desktop:new', description: 'New desktop', context: 'global', tier: 1 },
  { keys: 'Ctrl+Tab', action: 'desktop:cycle-next', description: 'Cycle to next desktop', context: 'global', tier: 1 },
  { keys: 'Ctrl+Shift+Tab', action: 'desktop:cycle-prev', description: 'Cycle to previous desktop', context: 'global', tier: 1 },
  // Ctrl+1 .. Ctrl+9 → jump to desktop N (zero-based action index)
  ...Array.from({ length: 9 }, (_, i) => ({
    keys: `Ctrl+${i + 1}`,
    action: `desktop:switch-${i}` as KeybindingAction,
    description: `Jump to desktop ${i + 1}`,
    context: 'global' as KeyContext,
    tier: 1 as const,
  })),
  { keys: 'Ctrl+Shift+B', action: 'rail:focus-toggle', description: 'Move focus to the rail and back to where you were', context: 'global', tier: 1 },
  { keys: 'Ctrl+/', action: 'command:focus', description: 'Focus command input', context: 'global', tier: 1 },
  // The convention every editor and browser shares. Also the status bar's Settings and its ⋯ menu.
  { keys: 'Ctrl+,', action: 'app:settings', description: 'Open Settings', context: 'global', tier: 1 },
  // The dock pair. Both also act from inside a focused terminal (terminal-focus.ts isDockChord), so
  // a running program can be sent away without first leaving its terminal. Never an Alt+arrow:
  // Claude Code and shells use every Alt+arrow combination (Shift+Alt included). Ctrl+Shift+D is a
  // different key event from Ctrl+D, so a terminal's EOF is untouched. Ctrl+Shift+E was passed
  // over: IBus (Linux) binds it to emoji input.
  { keys: 'Ctrl+Shift+D', action: 'dock:send', description: 'Send to dock: the terminal you are using, else the process in front; finished output is cleared', context: 'global', tier: 1 },
  { keys: 'Ctrl+Shift+F', action: 'dock:focus', description: 'Into the dock: select the most recently docked process', context: 'global', tier: 1 },

  // Tier 2: Shift+Alt
  { keys: 'Shift+Alt+N', action: 'process:new', description: 'New process', context: 'global', tier: 2 },
  { keys: 'Shift+Alt+K', action: 'process:kill', description: 'Kill foreground process', context: 'global', tier: 2 },
  { keys: 'Shift+Alt+P', action: 'process:picker', description: 'Open process picker', context: 'global', tier: 2 },

  // Tier 3: Ctrl+Alt
  { keys: 'Ctrl+Alt+P', action: 'desktop:overview', description: 'Desktop overview', context: 'global', tier: 3 },
  { keys: 'Ctrl+Alt+G', action: 'goto:open', description: 'Go to any terminal (filter by state, search)', context: 'global', tier: 3 },
  { keys: 'Ctrl+Alt+J', action: 'goto:blocked', description: 'Go to the next thing that needs you', context: 'global', tier: 3 },
  { keys: 'Ctrl+Alt+Q', action: 'questions:open', description: 'Questions: open the ones waiting on you, or put the keyboard in the notice column', context: 'global', tier: 3 },
  { keys: 'Ctrl+Alt+M', action: 'console:move', description: 'Move the focused terminal out of the console (or back)', context: 'global', tier: 3 },
  { keys: 'Ctrl+Alt+Z', action: 'console:undo-move', description: 'Undo the last move out of the console (for 10 s)', context: 'global', tier: 3 },
  { keys: 'Ctrl+Alt+H', action: 'console:target', description: 'Change the machine or shell the next command runs on', context: 'global', tier: 3 },
  ...Array.from({ length: 9 }, (_, i) => ({
    keys: `Ctrl+Alt+${i + 1}`,
    action: `console:machine-${i + 1}` as KeybindingAction,
    description: `Run the next command on machine ${i + 1} (numbers are in the target dialog)`,
    context: 'global' as KeyContext,
    tier: 3 as const
  })),
  { keys: 'Ctrl+Alt+L', action: 'shelf:jump', description: "Focus the pane's corner: what needs you, the undo offer, the live list (the live shelf in other panes)", context: 'global', tier: 3 },
  { keys: 'Ctrl+Alt+S', action: 'pane:split', description: 'Split: show the next terminal beside this one (again to close)', context: 'global', tier: 3 },
  { keys: 'Ctrl+Alt+O', action: 'pane:next-tab', description: "Other tab: switch this pane between its command line and the panels its program opened", context: 'global', tier: 3 },
  { keys: 'Ctrl+Alt+K', action: 'desktop:kill-all', description: 'Kill all processes', context: 'global', tier: 3 },

  // Tier 4: no modifier
  { keys: 'F1', action: 'help:toggle', description: 'Show / hide this help', context: 'global', tier: 4 },
];

/**
 * Walking the history. `Alt+Up` is the only entry point (from the command input, or from
 * anywhere in the terminal pane); the rest apply while a block header has focus. Bare letters
 * are safe here because a header is not a text field. Dispatched locally by Terminal.svelte.
 */
const BLOCK_BINDINGS: KeyBinding<BlockAction>[] = [
  { keys: 'Alt+Up', action: 'block:enter', description: 'Browse history blocks (from the input)', context: 'blocks' },
  { keys: 'Up', action: 'block:prev', description: 'Previous block', context: 'blocks' },
  { keys: 'Down', action: 'block:next', description: 'Next block (past the last returns to the input)', context: 'blocks' },
  { keys: 'Home', action: 'block:first', description: 'First block', context: 'blocks' },
  { keys: 'End', action: 'block:last', description: 'Last block', context: 'blocks' },
  { keys: 'P', action: 'block:prev-live', description: 'Previous running block', context: 'blocks' },
  { keys: 'N', action: 'block:next-live', description: 'Next running block', context: 'blocks' },
  { keys: 'Enter', action: 'block:toggle', description: 'Fold / unfold output', context: 'blocks' },
  { keys: 'Space', action: 'block:toggle', description: 'Fold / unfold output', context: 'blocks' },
  { keys: 'X', action: 'block:stop', description: 'Stop / dismiss the command; clear finished output', context: 'blocks' },
  { keys: 'D', action: 'block:dock', description: 'Dock the terminal to the right rail', context: 'blocks' },
  { keys: 'F', action: 'block:fullscreen', description: 'Toggle fullscreen terminal', context: 'blocks' },
  { keys: 'Esc', action: 'block:exit', description: 'Back to the command input', context: 'blocks' },
  { keys: '?', action: 'block:help', description: 'Open this help', context: 'blocks' },
];

const TREE_BINDINGS: KeyBinding<TreeAction>[] = [
  { keys: 'Down', action: 'tree:next', description: 'Move to next item', context: 'tree' },
  { keys: 'Up', action: 'tree:prev', description: 'Move to previous item', context: 'tree' },
  { keys: 'Right', action: 'tree:expand', description: 'Expand folder / enter children', context: 'tree' },
  { keys: 'Left', action: 'tree:collapse', description: 'Collapse folder / go to parent', context: 'tree' },
  { keys: 'Enter', action: 'tree:activate', description: 'Open / toggle item', context: 'tree' },
  { keys: 'Space', action: 'tree:activate', description: 'Open / toggle item', context: 'tree' },
  { keys: 'Home', action: 'tree:first', description: 'Jump to first item', context: 'tree' },
  { keys: 'End', action: 'tree:last', description: 'Jump to last item', context: 'tree' },
  { keys: 'I', action: 'tree:info', description: 'Toggle properties panel', context: 'tree' },
  // The action menu. `.` is the one-key form (no modifier, reachable on every layout without a
  // Menu key); Ctrl+. is the "quick actions" chord editors use; the Menu key and Shift+F10 are
  // the platform's own context-menu keys.
  { keys: '.', action: 'tree:menu', description: 'Open the action menu', context: 'tree' },
  { keys: 'Ctrl+.', action: 'tree:menu', description: 'Open the action menu', context: 'tree' },
  { keys: 'Menu', action: 'tree:menu', description: 'Open the action menu', context: 'tree' },
  { keys: 'Shift+F10', action: 'tree:menu', description: 'Open the action menu', context: 'tree' },
];

/**
 * The rail's trees (§5.1). Ctrl+Tab, Ctrl+1..9 and Ctrl+T are deliberately absent: they stay
 * global while the rail has focus (and the prefix key, Ctrl+B, is read before any context).
 */
const RAIL_BINDINGS: KeyBinding<RailAction>[] = [
  { keys: 'Down', action: 'rail:next', description: 'Next row', context: 'rail' },
  { keys: 'Up', action: 'rail:prev', description: 'Previous row', context: 'rail' },
  { keys: 'Home', action: 'rail:first', description: 'First row', context: 'rail' },
  { keys: 'End', action: 'rail:last', description: 'Last row', context: 'rail' },
  { keys: 'Right', action: 'rail:expand', description: 'Expand, then go to the first child', context: 'rail' },
  { keys: 'Left', action: 'rail:collapse', description: 'Collapse, then go to the parent', context: 'rail' },
  { keys: 'Enter', action: 'rail:open', description: 'Open it and go there', context: 'rail' },
  { keys: 'Ctrl+Enter', action: 'rail:open-stay', description: 'Open it and stay in the rail', context: 'rail' },
  { keys: 'Space', action: 'rail:toggle', description: 'Expand / collapse a desktop; open a child', context: 'rail' },
  { keys: 'Ctrl+W', action: 'rail:close', description: 'Close the focused desktop (nothing on other rows)', context: 'rail' },
  { keys: 'Delete', action: 'rail:close', description: 'Close the focused desktop (nothing on other rows)', context: 'rail' },
  { keys: 'F2', action: 'rail:rename', description: 'Rename the focused desktop', context: 'rail' },
  { keys: 'Ctrl+Shift+Up', action: 'rail:move-up', description: 'Move the focused desktop up', context: 'rail' },
  { keys: 'Ctrl+Shift+Down', action: 'rail:move-down', description: 'Move the focused desktop down', context: 'rail' },
  { keys: 'Ctrl+Z', action: 'rail:undo', description: 'Undo the last rail act', context: 'rail' },
  { keys: 'Shift+F10', action: 'rail:menu', description: 'Row menu', context: 'rail' },
  { keys: 'Menu', action: 'rail:menu', description: 'Row menu', context: 'rail' },
  { keys: 'Ctrl+.', action: 'rail:menu', description: 'Row menu', context: 'rail' },
  { keys: 'Esc', action: 'rail:leave', description: 'Back to where you were', context: 'rail' },
  // The one printable key: the rail has no type-ahead, so `/` is free (§5.1). Matched on the
  // character, not the key position — it is Shift+7 on a German layout.
  { keys: '/', action: 'rail:filter', description: 'Filter this list', context: 'rail' },
  // Panes are not moved from the rail, and the rail never switches desktops behind its focus.
  { keys: 'Ctrl+Left', action: 'rail:consume', description: 'Does nothing in the rail', context: 'rail' },
  { keys: 'Ctrl+Right', action: 'rail:consume', description: 'Does nothing in the rail', context: 'rail' },
  { keys: 'Ctrl+Up', action: 'rail:consume', description: 'Does nothing in the rail', context: 'rail' },
  { keys: 'Ctrl+Down', action: 'rail:consume', description: 'Does nothing in the rail', context: 'rail' },
];

/**
 * A focused git status panel. Letters and digits only act while focus is on the panel itself or
 * one of its buttons, never in its commit-message or name fields (see `matchGitAction`).
 */
const GIT_BINDINGS: KeyBinding<GitAction>[] = [
  { keys: '1', action: 'git:tab-changes', description: 'Changes tab', context: 'git' },
  { keys: '2', action: 'git:tab-log', description: 'Log tab', context: 'git' },
  { keys: '3', action: 'git:tab-branches', description: 'Branches tab', context: 'git' },
  { keys: '4', action: 'git:tab-stash', description: 'Stash tab', context: 'git' },
  { keys: '5', action: 'git:tab-tags', description: 'Tags tab', context: 'git' },
  { keys: '6', action: 'git:tab-reflog', description: 'Reflog tab', context: 'git' },
  { keys: 'R', action: 'git:refresh', description: 'Refresh status and the open tab', context: 'git' },
  { keys: 'F', action: 'git:fetch', description: 'Fetch (prune)', context: 'git' },
  { keys: 'L', action: 'git:pull', description: 'Pull', context: 'git' },
  { keys: 'P', action: 'git:push', description: 'Push', context: 'git' },
  { keys: 'A', action: 'git:stage-all', description: 'Stage everything', context: 'git' },
  { keys: 'U', action: 'git:unstage-all', description: 'Unstage everything', context: 'git' },
  { keys: 'C', action: 'git:commit', description: 'Go to the commit message', context: 'git' },
  { keys: 'S', action: 'git:stash', description: 'Stash the working tree', context: 'git' },
  { keys: 'B', action: 'git:new-branch', description: 'New branch', context: 'git' },
];

/**
 * The dock's cards, once Ctrl+Shift+F put the keyboard there. Bare keys: a card is not a text
 * field. Alt+Up/Down stays the list's own reorder (SortableList).
 */
const DOCK_BINDINGS: KeyBinding<DockAction>[] = [
  { keys: 'Down', action: 'dock:next', description: 'Next docked process', context: 'dock' },
  { keys: 'Up', action: 'dock:prev', description: 'Previous docked process', context: 'dock' },
  { keys: 'Right', action: 'dock:next', description: 'Next docked process', context: 'dock' },
  { keys: 'Left', action: 'dock:prev', description: 'Previous docked process', context: 'dock' },
  { keys: 'Home', action: 'dock:first', description: 'First docked process', context: 'dock' },
  { keys: 'End', action: 'dock:last', description: 'Last docked process', context: 'dock' },
  { keys: 'Enter', action: 'dock:undock', description: 'Bring it back: off the dock, to the front, last in the list', context: 'dock' },
  { keys: 'Space', action: 'dock:undock', description: 'Bring it back: off the dock, to the front, last in the list', context: 'dock' },
  { keys: 'Delete', action: 'dock:shutdown', description: 'Shut it down (asks first)', context: 'dock' },
  { keys: 'Esc', action: 'dock:leave', description: 'Back to where you were', context: 'dock' },
];

/**
 * After the prefix, one key (tmux's model). Unmodified keys only: the prefix chord pressed again
 * is the literal pass-through (prefix-key.svelte.ts), and `?` is matched on its character.
 */
const PREFIX_BINDINGS: KeyBinding<PrefixAction>[] = [
  { keys: 'D', action: 'dock:send', description: 'Send to dock: the terminal you are using, else the process in front; finished output is cleared', context: 'prefix' },
  { keys: 'E', action: 'dock:focus', description: 'Into the dock', context: 'prefix' },
  { keys: 'Tab', action: 'dock:focus', description: 'Into the dock', context: 'prefix' },
  { keys: 'Left', action: 'pane:focus-left', description: 'Focus the pane to the left', context: 'prefix' },
  { keys: 'Right', action: 'pane:focus-right', description: 'Focus the pane to the right', context: 'prefix' },
  { keys: 'Up', action: 'pane:focus-up', description: 'Focus the pane above', context: 'prefix' },
  { keys: 'Down', action: 'pane:focus-down', description: 'Focus the pane below', context: 'prefix' },
  { keys: 'N', action: 'desktop:next', description: 'Next desktop', context: 'prefix' },
  { keys: 'P', action: 'desktop:prev', description: 'Previous desktop', context: 'prefix' },
  { keys: 'C', action: 'process:new', description: 'New process', context: 'prefix' },
  { keys: 'X', action: 'process:kill', description: 'Kill the process in front (asks first)', context: 'prefix', confirm: true },
  { keys: 'Z', action: 'pane:zoom', description: 'Fullscreen the pane, or the live terminal block', context: 'prefix' },
  { keys: 'S', action: 'pane:split', description: 'Split: show the next terminal beside this one (again to close)', context: 'prefix' },
  { keys: 'B', action: 'sidebar:toggle-collapse', description: 'Toggle sidebar collapse', context: 'prefix' },
  { keys: '?', action: 'prefix:help', description: 'Show these prefix keys', context: 'prefix' },
];

/** All bindings, by context. */
export const KEYMAP: {
  global: KeyBinding<KeybindingAction>[];
  tree: KeyBinding<TreeAction>[];
  blocks: KeyBinding<BlockAction>[];
  rail: KeyBinding<RailAction>[];
  git: KeyBinding<GitAction>[];
  dock: KeyBinding<DockAction>[];
  prefix: KeyBinding<PrefixAction>[];
} = {
  global: GLOBAL_BINDINGS,
  tree: TREE_BINDINGS,
  blocks: BLOCK_BINDINGS,
  rail: RAIL_BINDINGS,
  git: GIT_BINDINGS,
  dock: DOCK_BINDINGS,
  prefix: PREFIX_BINDINGS,
};

// ---------------------------------------------------------------------------
// Combo normalisation + matching
// ---------------------------------------------------------------------------

const MODIFIER_TOKENS: Record<string, 'ctrl' | 'shift' | 'alt' | 'meta'> = {
  ctrl: 'ctrl', control: 'ctrl',
  shift: 'shift',
  alt: 'alt', option: 'alt',
  meta: 'meta', cmd: 'meta', command: 'meta', win: 'meta', super: 'meta',
};

/** Friendly key aliases → the canonical lowercased `KeyboardEvent.key`. */
const KEY_ALIASES: Record<string, string> = {
  left: 'arrowleft', right: 'arrowright', up: 'arrowup', down: 'arrowdown',
  esc: 'escape',
  menu: 'contextmenu',
  space: ' ', spacebar: ' ',
};

/** Canonicalise a single key token from config or an event's `key`. */
function canonicalKey(token: string): string {
  const lower = token.toLowerCase();
  return KEY_ALIASES[lower] ?? lower;
}

/** Build the canonical lookup signature, e.g. `cs:tab`, `c:1`, `:arrowdown`. */
function signature(mods: { ctrl: boolean; shift: boolean; alt: boolean; meta: boolean }, key: string): string {
  let prefix = '';
  if (mods.ctrl) prefix += 'c';
  if (mods.shift) prefix += 's';
  if (mods.alt) prefix += 'a';
  if (mods.meta) prefix += 'm';
  return `${prefix}:${key}`;
}

/** Parse a config `keys` string (e.g. `Ctrl+Shift+Tab`) into a signature. */
function parseBinding(keys: string): string {
  const mods = { ctrl: false, shift: false, alt: false, meta: false };
  let key = '';
  for (const raw of keys.split('+')) {
    const token = raw.trim();
    const mod = MODIFIER_TOKENS[token.toLowerCase()];
    if (mod) {
      mods[mod] = true;
    } else {
      key = canonicalKey(token);
    }
  }
  return signature(mods, key);
}

/** Compute the signature for a live keyboard event. */
function eventSignature(event: KeyboardEvent): string {
  return signature(
    { ctrl: event.ctrlKey, shift: event.shiftKey, alt: event.altKey, meta: event.metaKey },
    canonicalKey(event.key),
  );
}

/** Pre-compiled signature → action tables, one per context. */
const COMPILED: Record<KeyContext, Map<string, KeybindingAction | TreeAction | BlockAction | RailAction | GitAction | DockAction | PrefixAction>> = {
  global: new Map(GLOBAL_BINDINGS.map((b) => [parseBinding(b.keys), b.action])),
  tree: new Map(TREE_BINDINGS.map((b) => [parseBinding(b.keys), b.action])),
  blocks: new Map(BLOCK_BINDINGS.map((b) => [parseBinding(b.keys), b.action])),
  rail: new Map(RAIL_BINDINGS.map((b) => [parseBinding(b.keys), b.action])),
  git: new Map(GIT_BINDINGS.map((b) => [parseBinding(b.keys), b.action])),
  dock: new Map(DOCK_BINDINGS.map((b) => [parseBinding(b.keys), b.action])),
  // `?` is matched on its character in matchPrefixBinding, so it never needs a signature here.
  prefix: new Map(PREFIX_BINDINGS.filter((b) => b.keys !== '?').map((b) => [parseBinding(b.keys), b.action])),
};

/** Focus is somewhere typing goes: a key there is a character, never a command. */
function isTextEntry(target: EventTarget | null): boolean {
  if (!target || typeof (target as Element).tagName !== 'string') return false;
  const el = target as HTMLElement;
  const tag = el.tagName.toLowerCase();
  if (tag === 'textarea' || tag === 'select' || el.isContentEditable) return true;
  if (tag !== 'input') return false;
  const type = ((el as HTMLInputElement).type || 'text').toLowerCase();
  return !['checkbox', 'radio', 'button', 'submit', 'reset'].includes(type);
}

function createKeybindingsStore() {
  /** Match a keyboard event against the `global` context. */
  function processKeyEvent(event: KeyboardEvent): KeybindingAction | null {
    return (COMPILED.global.get(eventSignature(event)) as KeybindingAction) ?? null;
  }

  /** Match a keyboard event against the `tree` context. */
  function matchTreeAction(event: KeyboardEvent): TreeAction | null {
    return (COMPILED.tree.get(eventSignature(event)) as TreeAction) ?? null;
  }

  /** Match a keyboard event against the `rail` context (a focused rail row). */
  function matchRailAction(event: KeyboardEvent): RailAction | null {
    // `/` is whatever chord types it on this layout (Shift+7 on German), so it is matched on the
    // character; only Ctrl/Alt/Meta make it something else (Ctrl+/ is the global command focus).
    if (event.key === '/' && !event.ctrlKey && !event.altKey && !event.metaKey) return 'rail:filter';
    return (COMPILED.rail.get(eventSignature(event)) as RailAction) ?? null;
  }

  /** Match a keyboard event against the `blocks` context (a focused history block). */
  function matchBlockAction(event: KeyboardEvent): BlockAction | null {
    // '?' arrives as Shift+/ on most layouts; the signature is built from event.key, so match it bare.
    const sig = event.key === '?' ? '?' : null;
    if (sig) return 'block:help';
    return (COMPILED.blocks.get(eventSignature(event)) as BlockAction) ?? null;
  }

  /** Match a keyboard event against the `git` context (a focused git status panel). */
  function matchGitAction(event: KeyboardEvent): GitAction | null {
    if (event.repeat || isTextEntry(event.target)) return null;
    return (COMPILED.git.get(eventSignature(event)) as GitAction) ?? null;
  }

  /**
   * The key pressed after the prefix, as its binding (action and whether it asks first), or null
   * when nothing is bound to it. `?` is Shift+/ on most layouts, so it is matched on the character.
   */
  function matchPrefixBinding(event: KeyboardEvent): KeyBinding<PrefixAction> | null {
    if (event.key === '?' && !event.ctrlKey && !event.altKey && !event.metaKey) {
      return PREFIX_BINDINGS.find((b) => b.keys === '?') ?? null;
    }
    const sig = eventSignature(event);
    return PREFIX_BINDINGS.find((b) => b.keys !== '?' && parseBinding(b.keys) === sig) ?? null;
  }

  function getPrefixBindings(): KeyBinding<PrefixAction>[] {
    return PREFIX_BINDINGS;
  }

  /** Match a keyboard event against the `dock` context (a focused dock card). */
  function matchDockAction(event: KeyboardEvent): DockAction | null {
    return (COMPILED.dock.get(eventSignature(event)) as DockAction) ?? null;
  }

  function getDockBindings(): KeyBinding<DockAction>[] {
    return DOCK_BINDINGS;
  }

  function getGitBindings(): KeyBinding<GitAction>[] {
    return GIT_BINDINGS;
  }

  function getBlockBindings(): KeyBinding<BlockAction>[] {
    return BLOCK_BINDINGS;
  }

  function getBindings(): KeyBinding<KeybindingAction>[] {
    return GLOBAL_BINDINGS;
  }

  function getBindingsByTier(tier: 1 | 2 | 3 | 4): KeyBinding<KeybindingAction>[] {
    return GLOBAL_BINDINGS.filter((b) => b.tier === tier);
  }

  function getTreeBindings(): KeyBinding<TreeAction>[] {
    return TREE_BINDINGS;
  }

  /** The rail's keys for the help overlay, minus the swallowed ones (they do nothing to show). */
  function getRailBindings(): KeyBinding<RailAction>[] {
    return RAIL_BINDINGS.filter((b) => b.action !== 'rail:consume');
  }

  /** Look up the display combo (e.g. `Ctrl+/`) bound to an action, if any. */
  function getKeysForAction(action: KeybindingAction | TreeAction): string | null {
    return (
      GLOBAL_BINDINGS.find((b) => b.action === action)?.keys ??
      TREE_BINDINGS.find((b) => b.action === action)?.keys ??
      null
    );
  }

  return {
    processKeyEvent,
    matchTreeAction,
    matchRailAction,
    matchBlockAction,
    matchGitAction,
    matchDockAction,
    getDockBindings,
    matchPrefixBinding,
    getPrefixBindings,
    getGitBindings,
    getBlockBindings,
    getBindings,
    getBindingsByTier,
    getTreeBindings,
    getRailBindings,
    getKeysForAction,
  };
}

export const keybindingsStore = createKeybindingsStore();
