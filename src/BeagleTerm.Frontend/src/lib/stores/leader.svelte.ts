/**
 * The leader key and its menu (docs/features/leader-key.md): the one place that holds the leader's
 * state, the pause timer, the learned layout, the usage counts and the user's KDL bindings. Every
 * decision is leader/machine.ts's and leader/assign.ts's; this is the wiring.
 *
 * Usage counts are local and closed: an id of the command tree and a number, kept in the app's own
 * database (`ui:pref` `leader.usage`). No arguments, paths or text, and nothing is ever sent anywhere.
 */
import { flushSync } from 'svelte';
import { contributePreference } from '$lib/stores/preferences.svelte';
import { loadUiPrefs } from '$lib/stores/ui-prefs';
import { send } from '$lib/stores/messages';
import { tryRequest } from '$lib/stores/rpc';
import {
  chordLabel, codeOfTypedKey, keyLabel, LEADER_CHORDS, type KeyFacts, type LayoutLabels, type LeaderChord
} from '$lib/leader/keys';
import {
  layoutTree, diffLayouts, type KeyMove, type KeyOverride, type LeaderLayout, type LearnedKeys
} from '$lib/leader/assign';
import { IDLE, levelAt, reduce, type LeaderInput, type LeaderOutcome, type LeaderState } from '$lib/leader/machine';
import { leaderGroups, leaderLeafIds, onLeaderGroupsChange } from '$lib/leader/tree';

/** The menu shows only after this long without a key, so a sequence typed from memory never flashes it. */
export const LEADER_MENU_DELAY_MS = 300;

export const USAGE_KEY = 'leader.usage';
export const LAYOUT_KEY = 'leader.layout';
/** The layout before the last applied re-optimize, so it can be taken back. */
export const PREVIOUS_LAYOUT_KEY = 'leader.layout.previous';
export const MOVED_NOTICE_KEY = 'leader.movedNotice';

export const leaderKeyPreference = contributePreference({
  id: 'keyboard.prefix',
  section: 'Terminal',
  title: 'Leader key',
  description:
    'Press it to reach every command of the app from anywhere, inside a running program too; a menu ' +
    'lists the keys if you pause. Pressed twice it sends itself to the program. Pick Ctrl+B for the ' +
    'old prefix. A `leader` line in keys.kdl wins over this.',
  type: 'enum',
  default: "ctrl+'",
  values: [
    { value: "ctrl+'", label: "Ctrl+'", description: 'The default' },
    { value: 'ctrl+b', label: 'Ctrl+B', description: 'The tmux default, and the app’s old prefix' },
    { value: 'ctrl+a', label: 'Ctrl+A', description: 'The screen default' },
    { value: 'ctrl+space', label: 'Ctrl+Space' },
    { value: 'ctrl+]', label: 'Ctrl+]' },
    { value: 'off', label: 'Off', description: 'No leader key' }
  ]
});

/** keys.kdl as the backend read it. */
export interface KeyConfig {
  leader: string | null;
  binds: { key: string; id: string; in?: string | null; source: string }[];
  problems: string[];
}

export interface ReoptimizeProposal {
  moves: { id: string; label: string; from: string | null; to: string | null; uses: number }[];
  /** Commands run since counting began. */
  total: number;
  learned: LearnedKeys;
}

function parseJson<T>(raw: string | null): T | null {
  if (!raw) return null;
  try { return JSON.parse(raw) as T; } catch { return null; }
}

/** The stored counts, keeping only positive numbers. */
function parseUsage(raw: string | null): Record<string, number> {
  const out: Record<string, number> = {};
  for (const [id, n] of Object.entries(parseJson<Record<string, unknown>>(raw) ?? {})) {
    if (typeof n === 'number' && Number.isFinite(n) && n > 0) out[id] = n;
  }
  return out;
}

function parseLearned(raw: string | null): LearnedKeys | null {
  const v = parseJson<LearnedKeys>(raw);
  return v && v.v === 1 && v.root && v.groups ? v : null;
}

/** `next` over `prev`, keeping the keys of commands that are absent right now and whose key stayed free. */
export function mergeLearned(prev: LearnedKeys | null, next: LearnedKeys): LearnedKeys {
  if (!prev) return next;
  const level = (a: Record<string, string> = {}, b: Record<string, string> = {}) => {
    const ids = new Set(Object.values(b));
    const out = { ...b };
    for (const [code, id] of Object.entries(a)) if (!out[code] && !ids.has(id)) out[code] = id;
    return out;
  };
  const groups: LearnedKeys['groups'] = {};
  for (const g of new Set([...Object.keys(prev.groups), ...Object.keys(next.groups)])) {
    groups[g] = level(prev.groups[g], next.groups[g]);
  }
  return { v: 1, root: level(prev.root, next.root), groups };
}

export function createLeaderStore(preferred: () => LeaderChord = () => leaderKeyPreference.value as LeaderChord) {
  let state = $state.raw<LeaderState>(IDLE);
  let usage = $state.raw<Record<string, number>>({});
  let learned = $state.raw<LearnedKeys | null>(null);
  let config = $state.raw<KeyConfig | null>(null);
  let labels = $state.raw<LayoutLabels | null>(null);
  let groupsVersion = $state(0);
  let cheatSheetOpen = $state(false);
  let proposal = $state.raw<ReoptimizeProposal | null>(null);
  let previous = $state.raw<LearnedKeys | null>(null);
  /** The stored counts and layout have answered: only then is either written. */
  let loaded = false;
  let movedNoticeShown = true;
  /** Counted before the stored counts answered. */
  const early: string[] = [];
  let timer: ReturnType<typeof setTimeout> | null = null;

  const overrides = $derived.by((): { list: KeyOverride[]; problems: string[] } => {
    const list: KeyOverride[] = [];
    const problems = [...(config?.problems ?? [])];
    for (const b of config?.binds ?? []) {
      const code = codeOfTypedKey(b.key, labels);
      if (!code) { problems.push(`${b.source}: "${b.key}" is not a key the menu uses`); continue; }
      list.push({ code, id: b.id, ...(b.in ? { in: b.in } : {}), source: b.source });
    }
    return { list, problems };
  });

  function compute(pins: LearnedKeys | null, prefer: LearnedKeys | null = null): LeaderLayout {
    void groupsVersion;
    return layoutTree({
      groups: leaderGroups(), usage, learned: pins, overrides: overrides.list, prefer,
      labelOf: (code) => keyLabel(code, labels)
    });
  }
  const layout = $derived(compute(learned));

  const chord = $derived.by((): LeaderChord => {
    const own = config?.leader?.toLowerCase() as LeaderChord | undefined;
    return own && LEADER_CHORDS.includes(own) ? own : preferred();
  });

  function write(key: string, value: unknown): void {
    send('ui:pref:set', { key, value: typeof value === 'string' ? value : JSON.stringify(value) });
  }

  /** Keeps what the layout placed, so keys do not move under the user as their use changes. */
  function adopt(): void {
    if (!loaded) return;
    const next = mergeLearned(learned, layout.learned);
    if (JSON.stringify(next) === JSON.stringify(learned)) return;
    learned = next;
    write(LAYOUT_KEY, next);
  }

  function stopTimer(): void {
    if (timer) { clearTimeout(timer); timer = null; }
  }

  function dispatch(input: LeaderInput): LeaderOutcome {
    const step = reduce(state, input, layout, chord);
    if (step.state !== state) {
      state = step.state;
      if (!state.armed || state.shown) stopTimer();
      flushSync();
    }
    if (step.armTimer) {
      stopTimer();
      timer = setTimeout(() => { timer = null; dispatch({ type: 'pause' }); }, LEADER_MENU_DELAY_MS);
    }
    return step.outcome;
  }

  /** One use of a command of the tree. Anything that is not one is not counted. */
  function record(id: string): void {
    // Opening the re-optimize question is not use of the keys it asks about.
    if (id === 'leader:reoptimize' || !leaderLeafIds().has(id)) return;
    if (!loaded) { early.push(id); return; }
    usage = { ...usage, [id]: (usage[id] ?? 0) + 1 };
    write(USAGE_KEY, usage);
  }

  /** Reads the stored counts and layout, keys.kdl and the keyboard's labels. Returns the stop. */
  function initialize(): () => void {
    const abort = new AbortController();
    const stored = new Map<string, string | null>();
    void loadUiPrefs([USAGE_KEY, LAYOUT_KEY, PREVIOUS_LAYOUT_KEY, MOVED_NOTICE_KEY], (k, v) => stored.set(k, v),
      { signal: abort.signal, label: 'leader' }).then((all) => {
      // A reply that never came: keep the defaults in memory and write nothing over what is stored.
      if (!all || abort.signal.aborted) return;
      usage = parseUsage(stored.get(USAGE_KEY) ?? null);
      learned = parseLearned(stored.get(LAYOUT_KEY) ?? null);
      previous = parseLearned(stored.get(PREVIOUS_LAYOUT_KEY) ?? null);
      movedNoticeShown = !!stored.get(MOVED_NOTICE_KEY);
      loaded = true;
      for (const id of early.splice(0)) record(id);
      adopt();
    });
    void tryRequest<KeyConfig>('keys:config:get', {}, { resultTypes: ['keys:config'], signal: abort.signal })
      .then((outcome) => {
        if (!outcome.ok || abort.signal.aborted) return;
        config = outcome.value;
        flushSync();
      });
    const keyboard = (globalThis.navigator as { keyboard?: { getLayoutMap?: () => Promise<LayoutLabels> } } | undefined)?.keyboard;
    keyboard?.getLayoutMap?.().then(
      (map) => { if (!abort.signal.aborted) labels = map; },
      () => { /* refused (no permission): the US labels stand */ });
    const unsubscribe = onLeaderGroupsChange(() => {
      groupsVersion++;
      flushSync();
      adopt();
    });
    return () => { abort.abort(); unsubscribe(); stopTimer(); };
  }

  function movesBetween(from: LeaderLayout, to: LearnedKeys): ReoptimizeProposal['moves'] {
    const names = new Map<string, string>();
    for (const g of leaderGroups()) {
      names.set(`+${g.id}`, `+${g.label}`);
      for (const i of g.items) names.set(i.id, i.label);
    }
    const spell = (path: string[] | null) => path ? path.map((c) => keyLabel(c, labels)).join(' ') : null;
    return diffLayouts(from.learned, to).map((m: KeyMove) => ({
      id: m.id, label: names.get(m.id) ?? m.id, from: spell(m.from), to: spell(m.to), uses: usage[m.id] ?? 0
    }));
  }

  return {
    /** Armed, the level walked to, and whether the menu shows. Reactive. */
    get state() { return state; },
    get layout() { return layout; },
    /** The level the menu lists. */
    get level() { return levelAt(layout, state.path) ?? layout.root; },
    get chord() { return chord; },
    /** The leader as written for people (`Ctrl+'`). */
    get label() { return chordLabel(chord); },
    get usage() { return usage; },
    /** keys.kdl lines that could not be applied. */
    get problems() { return [...overrides.problems, ...layout.problems]; },
    get cheatSheetOpen() { return cheatSheetOpen; },
    get proposal() { return proposal; },
    keyLabel: (code: string) => keyLabel(code, labels),

    initialize,
    record,

    /** Feed every keydown here first (window-keys.ts, the capture listener). */
    handle(event: KeyboardEvent & KeyFacts): LeaderOutcome {
      return dispatch({ type: 'key', event });
    },
    /** A click on an entry of the shown menu. */
    pick(code: string): LeaderOutcome { return dispatch({ type: 'pick', code }); },
    up(): void { dispatch({ type: 'up' }); },
    /** The menu's ×, a click outside it. */
    close(): void { dispatch({ type: 'close' }); },
    /** The window lost focus. */
    reset(): void { dispatch({ type: 'blur' }); },

    openCheatSheet(): void { cheatSheetOpen = true; flushSync(); },
    closeCheatSheet(): void { cheatSheetOpen = false; flushSync(); },

    /** What "re-optimize my keys" would move; nothing changes until `applyReoptimize`. */
    proposeReoptimize(): void {
      const next = compute(null, layout.learned).learned;
      proposal = { learned: next, moves: movesBetween(layout, next), total: Object.values(usage).reduce((a, b) => a + b, 0) };
      flushSync();
    },
    applyReoptimize(): void {
      if (!proposal) return;
      previous = layout.learned;
      learned = proposal.learned;
      if (loaded) {
        write(LAYOUT_KEY, learned);
        write(PREVIOUS_LAYOUT_KEY, previous);
      }
      proposal = null;
      flushSync();
    },
    closeReoptimize(): void { proposal = null; flushSync(); },
    /** There are keys from before the last applied re-optimize. */
    get canRestore() { return previous !== null; },
    restorePrevious(): void {
      if (!previous) return;
      learned = previous;
      previous = null;
      proposal = null;
      if (loaded) {
        write(LAYOUT_KEY, learned);
        write(PREVIOUS_LAYOUT_KEY, '');
      }
      flushSync();
    },

    /**
     * True once, ever: the user pressed Ctrl+B, the app's old prefix, while the leader is Ctrl+'.
     * The key still goes on to the program; the caller says where the prefix went.
     */
    takeMovedNotice(event: KeyFacts): boolean {
      if (movedNoticeShown || chord !== "ctrl+'") return false;
      if (!event.ctrlKey || event.shiftKey || event.altKey || event.metaKey || event.key.toLowerCase() !== 'b') return false;
      movedNoticeShown = true;
      write(MOVED_NOTICE_KEY, '1');
      return true;
    }
  };
}

export type LeaderStore = ReturnType<typeof createLeaderStore>;

export const leaderStore = createLeaderStore();
