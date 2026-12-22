/**
 * The leader's state machine as a pure reducer: (state, input) → (state, what to do with the key).
 * tests/Statewalk/models/leader-menu.kdl is its model; docs/states/leader-menu.md is generated from it.
 *
 *   Idle ──leader──▶ Armed ──pause──▶ Open
 *                     │ group key        │ group key
 *                     ▼                  ▼
 *                   Inside ──pause──▶ InsideOpen
 *
 * A command's key runs from any armed state; Esc, blur, × cancel; Backspace goes up a level (and cancels
 * at the top); the leader again sends Ctrl+' on to the program from Armed (before the menu shows) and
 * cancels anywhere else. A key bound to nothing shows the menu and stays: it never reaches the program.
 *
 * The store (leader.svelte.ts) owns the timer and the DOM; this file owns every decision, so the model's
 * rules are tested here without either.
 */
import { LONE_MODIFIERS, isLeaderChord, type KeyFacts, type LeaderChord } from './keys';
import type { LeaderLayout, LeaderLevel } from './assign';

export interface LeaderState {
  armed: boolean;
  /** Group ids walked from the root (empty: the top level). */
  path: string[];
  /** The menu is on screen (the user paused, or pressed a key bound to nothing). */
  shown: boolean;
  /** The last key that selected nothing, for the menu to say so. */
  missed: string | null;
}

export const IDLE: LeaderState = Object.freeze({ armed: false, path: [], shown: false, missed: null }) as LeaderState;

export type LeaderInput =
  | { type: 'key'; event: KeyFacts & { isComposing?: boolean; repeat?: boolean } }
  | { type: 'pause' }
  | { type: 'blur' }
  | { type: 'close' }
  /** A click on an entry of the shown menu: same as its key. */
  | { type: 'pick'; code: string }
  | { type: 'up' };

/** What becomes of the key (or the click) that was the input. */
export type LeaderOutcome =
  /** Not the leader's: the key goes on as if there were no leader. */
  | { kind: 'pass' }
  /** The leader's: swallow the key. */
  | { kind: 'consume' }
  /** The doubled leader: let this keydown through, so the program receives the chord. */
  | { kind: 'literal' }
  /** Run a command. */
  | { kind: 'run'; id: string; confirm: boolean };

export interface LeaderStep {
  state: LeaderState;
  outcome: LeaderOutcome;
  /** Start (or restart) the pause timer: the menu shows if nothing else comes first. */
  armTimer: boolean;
}

export function levelAt(layout: LeaderLayout, path: readonly string[]): LeaderLevel | null {
  let level: LeaderLevel = layout.root;
  for (const id of path) {
    const next = level.entries.find((e) => e.kind === 'group' && e.group.id === id);
    if (!next || next.kind !== 'group') return null;
    level = next.group;
  }
  return level;
}

function step(state: LeaderState, outcome: LeaderOutcome, armTimer = false): LeaderStep {
  return { state, outcome, armTimer };
}

const CONSUME: LeaderOutcome = { kind: 'consume' };
const PASS: LeaderOutcome = { kind: 'pass' };

/** Select `code` (a selector key) at the current level. */
function select(state: LeaderState, layout: LeaderLayout, code: string, missedLabel: string): LeaderStep {
  const level = levelAt(layout, state.path);
  const entry = level?.entries.find((e) => e.code === code);
  if (!entry) return step({ ...state, shown: true, missed: missedLabel }, CONSUME);
  if (entry.kind === 'group') {
    // Down a level. A shown menu stays shown (the user is reading it); a hidden one waits for a pause again.
    return step({ ...state, path: [...state.path, entry.group.id], missed: null }, CONSUME, !state.shown);
  }
  return step(IDLE, { kind: 'run', id: entry.leaf.id, confirm: !!entry.leaf.confirm });
}

export function reduce(
  state: LeaderState,
  input: LeaderInput,
  layout: LeaderLayout,
  chord: LeaderChord,
): LeaderStep {
  switch (input.type) {
    case 'pause':
      return state.armed && !state.shown ? step({ ...state, shown: true }, CONSUME) : step(state, PASS);
    case 'blur':
    case 'close':
      return step(IDLE, state.armed ? CONSUME : PASS);
    case 'up':
      if (!state.armed) return step(state, PASS);
      return state.path.length === 0 ? step(IDLE, CONSUME) : step({ ...state, path: state.path.slice(0, -1), missed: null }, CONSUME);
    case 'pick':
      return state.armed ? select(state, layout, input.code, input.code) : step(state, PASS);
    case 'key':
      break;
  }

  const event = input.event;
  // The keyboard repeating a held leader is one press, not two.
  if (event.repeat && isLeaderChord(event, chord)) return step(state, CONSUME);
  if (!state.armed) {
    if (event.isComposing || !isLeaderChord(event, chord)) return step(state, PASS);
    return step({ armed: true, path: [], shown: false, missed: null }, CONSUME, true);
  }
  // A modifier on its way to a chord (Shift for ?), or a dead key mid-composition: neither selects nor cancels.
  if (event.isComposing || LONE_MODIFIERS.has(event.key)) return step(state, PASS);
  if (isLeaderChord(event, chord)) {
    // Doubled before anything showed: the program gets the chord. Otherwise it is the way out.
    return !state.shown && state.path.length === 0 ? step(IDLE, { kind: 'literal' }) : step(IDLE, CONSUME);
  }
  if (event.key === 'Escape') return step(IDLE, CONSUME);
  if (event.key === 'Backspace') return reduce(state, { type: 'up' }, layout, chord);

  const level = levelAt(layout, state.path);
  // Fixed keys first: they are not selectors (arrows, digits, ?), matched on what the key types.
  const fixed = level?.fixed.find((f) => f.key === event.key) ?? null;
  if (fixed && !event.ctrlKey && !event.altKey && !event.metaKey) return step(IDLE, { kind: 'run', id: fixed.id, confirm: false });
  // Selectors are physical keys. A modified selector (Ctrl+F) is not one: it selects nothing.
  if (event.ctrlKey || event.altKey || event.metaKey) return step({ ...state, shown: true, missed: describe(event) }, CONSUME);
  return select(state, layout, event.code, describe(event));
}

/** The key as the user would name it, for "nothing on …". */
function describe(event: KeyFacts): string {
  const mods = [event.ctrlKey && 'Ctrl', event.altKey && 'Alt', event.metaKey && 'Meta'].filter(Boolean).join('+');
  const key = event.key === ' ' ? 'Space' : event.key.length === 1 ? event.key.toLowerCase() : event.key;
  return mods ? `${mods}+${key}` : key;
}
