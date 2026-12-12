/**
 * The phone's key bar (DESIGN.md "Key bar"): which keys show in its one row, in what order, and what goes behind
 * "more" (⋯) — so the bar never scrolls sideways and Enter is never off screen, at any phone width, keyboard up or not.
 *
 * Pure and DOM-free: the view measures the bar's width and asks {@link layoutKeyBar}; the order may adapt to how
 * often the user presses each key on THIS device ({@link orderByUsage}, counts in localStorage), but Enter is pinned
 * to the end of the row whatever the counts say, and the order is read once per view (a key never moves under a
 * finger mid-press).
 */
import type { KeyName } from './screen-model';

/** A key bar slot: a key, the Ctrl menu ({@link CTRL_COMMON}), or the `/` commands sheet (agent terminals only). */
export type BarKey = KeyName | 'ctrl' | 'slash';

/**
 * Every key the bar offers, most useful first (Enter is pinned and not in this list) — the seed the usage counts
 * re-rank. Five fit beside ⋯ and Enter at 360–390 px, and they are what an agent's terminal is driven with: Esc
 * (interrupt), ^C, ↑/↓ (menus, history) and → (Claude Code accepts and expands a suggestion with it). Tab and ←
 * come next; Ctrl is a menu of combinations (^C has its own key), so it is near the end, with `/` (the agent's
 * slash commands, `commands-model.ts`) beside it.
 */
export const DEFAULT_ORDER: readonly BarKey[] = [
  'esc', 'ctrlC', 'up', 'down', 'right', 'tab', 'left', 'ctrl', 'slash', 'pageUp', 'pageDown'
];

/** A touch target's smallest side (WCAG 2.5.5 / the platform guidelines): no key is narrower. */
export const MIN_KEY_PX = 44;
/** The gap between keys. */
export const KEY_GAP_PX = 6;

export interface KeyBarLayout {
  /** The row, left to right: keys, then ⋯ when anything overflows, then Enter — always last, always shown. */
  row: Array<BarKey | 'more' | 'enter'>;
  /** What did not fit, in order: the second row ⋯ opens. Empty when everything fits. */
  overflow: BarKey[];
}

/** How many {@link MIN_KEY_PX} keys fit side by side in `width` px with {@link KEY_GAP_PX} between them. */
export function slotsFor(width: number, minKey = MIN_KEY_PX, gap = KEY_GAP_PX): number {
  if (!(width > 0)) return 0;
  return Math.max(0, Math.floor((width + gap) / (minKey + gap)));
}

/**
 * The bar for a row `width` px wide. Enter always takes the last slot; when the rest do not all fit, ⋯ takes the
 * one before it and the keys that did not fit go to `overflow`. A width too small even for ⋯ and Enter still shows
 * both (they shrink no further than {@link MIN_KEY_PX}; better a tight row than no Enter).
 */
export function layoutKeyBar(width: number, order: readonly BarKey[] = DEFAULT_ORDER): KeyBarLayout {
  const keys = order.filter((k, i) => order.indexOf(k) === i && (k as string) !== 'enter');
  const slots = Math.max(2, slotsFor(width));
  if (keys.length + 1 <= slots) return { row: [...keys, 'enter'], overflow: [] };
  const fit = Math.max(0, slots - 2);
  return { row: [...keys.slice(0, fit), 'more', 'enter'], overflow: keys.slice(fit) };
}

/** Per-key press counts, as kept on the device. */
export type KeyUsage = Partial<Record<BarKey, number>>;

/**
 * The default order re-ranked by use: keys pressed more often move ahead, ties keep the default order. A key needs
 * a clear lead ({@link USAGE_LEAD} presses) to pass one ranked above it by default, so the bar does not reshuffle
 * on a handful of taps. Enter is never in the order — it is pinned.
 */
export const USAGE_LEAD = 5;

export function orderByUsage<K extends string = BarKey>(
  usage: Partial<Record<K, number>> | null | undefined,
  base: readonly K[] = DEFAULT_ORDER as unknown as readonly K[]
): K[] {
  const order = [...base];
  if (!usage) return order;
  const n = (k: K) => Math.max(0, Number(usage[k]) || 0);
  // Insertion sort with a threshold: stable, and only a clear lead moves a key forward.
  for (let i = 1; i < order.length; i++) {
    const k = order[i];
    let j = i;
    while (j > 0 && n(k) >= n(order[j - 1]) + USAGE_LEAD) {
      order[j] = order[j - 1];
      j--;
    }
    order[j] = k;
  }
  return order;
}

const USAGE_KEY = 'beagle.mobile.keyUsage';
/** Counts stop growing here (halved together), so an old habit can be overtaken by a new one. */
const USAGE_CAP = 1000;

function loadUsage<K extends string>(storageKey: string, known: readonly K[], storage: Pick<Storage, 'getItem'> | null): Partial<Record<K, number>> {
  try {
    const raw = storage?.getItem(storageKey);
    const parsed = raw ? (JSON.parse(raw) as unknown) : null;
    if (!parsed || typeof parsed !== 'object') return {};
    const out: Partial<Record<K, number>> = {};
    for (const k of known) {
      const v = (parsed as Record<string, unknown>)[k];
      if (typeof v === 'number' && Number.isFinite(v) && v > 0) out[k] = Math.floor(v);
    }
    return out;
  } catch {
    return {};
  }
}

function recordUse<K extends string>(storageKey: string, known: readonly K[], key: K,
  storage: Pick<Storage, 'getItem' | 'setItem'> | null): Partial<Record<K, number>> {
  const usage = loadUsage(storageKey, known, storage);
  if (!known.includes(key)) return usage;
  usage[key] = (usage[key] ?? 0) + 1;
  if ((usage[key] ?? 0) > USAGE_CAP) for (const k of Object.keys(usage) as K[]) usage[k] = Math.floor((usage[k] ?? 0) / 2);
  try {
    storage?.setItem(storageKey, JSON.stringify(usage));
  } catch {
    // Storage full or blocked: the order simply stays the default.
  }
  return usage;
}

/** The device's key counts, or {} when none are kept (or storage is unavailable). */
export function loadKeyUsage(storage: Pick<Storage, 'getItem'> | null = safeStorage()): KeyUsage {
  return loadUsage(USAGE_KEY, DEFAULT_ORDER, storage);
}

/** Counts one press of `key` and returns the new counts (Enter is pinned and not counted). */
export function recordKeyUse(key: BarKey | 'enter', storage: Pick<Storage, 'getItem' | 'setItem'> | null = safeStorage()): KeyUsage {
  if (key === 'enter') return loadKeyUsage(storage);
  return recordUse(USAGE_KEY, DEFAULT_ORDER, key, storage);
}

function safeStorage(): Storage | null {
  try {
    return typeof localStorage === 'undefined' ? null : localStorage;
  } catch {
    return null;
  }
}

// ---- Ctrl ------------------------------------------------------------------------------------------

/**
 * The control code Ctrl+`ch` sends, or null when Ctrl does nothing to it: a letter (either case) → 0x01–0x1A,
 * and `@ [ \ ] ^ _ ?` → NUL, ESC, FS, GS, RS, US, DEL, as a terminal's keyboard sends them. Space is NUL.
 */
export function ctrlChar(ch: string): string | null {
  if (ch.length !== 1) return null;
  const c = ch.toUpperCase().charCodeAt(0);
  if (c >= 0x41 && c <= 0x5a) return String.fromCharCode(c - 0x40);
  switch (ch) {
    case '@':
    case ' ':
      return '\x00';
    case '[':
      return '\x1b';
    case '\\':
      return '\x1c';
    case ']':
      return '\x1d';
    case '^':
      return '\x1e';
    case '_':
      return '\x1f';
    case '?':
      return '\x7f';
    default:
      return null;
  }
}

// ---- the Ctrl menu ---------------------------------------------------------------------------------

/** A Ctrl combination the menu offers: the character Ctrl goes with, and (common ones) what it does. */
export interface CtrlCombo {
  /** The character, upper case for a letter: `R`, `[`. */
  ch: string;
  /** What it is for, in a few words; absent in the alphabet grid. */
  hint?: string;
}

/**
 * The combinations a terminal user reaches for, in the menu's default order (re-ranked by use on this device,
 * {@link ctrlMenu}): the shell's and readline's, then Claude Code's own (O transcript, T task list, B send to the
 * background, G edit the prompt in $EDITOR).
 */
export const CTRL_COMMON: readonly CtrlCombo[] = [
  { ch: 'C', hint: 'Interrupt' },
  { ch: 'D', hint: 'End of input / exit' },
  { ch: 'R', hint: 'Search history' },
  { ch: 'L', hint: 'Clear screen' },
  { ch: 'Z', hint: 'Suspend' },
  { ch: 'A', hint: 'Line start' },
  { ch: 'E', hint: 'Line end' },
  { ch: 'U', hint: 'Delete to line start' },
  { ch: 'K', hint: 'Delete to line end' },
  { ch: 'W', hint: 'Delete word' },
  { ch: 'O', hint: 'Claude: transcript' },
  { ch: 'T', hint: 'Claude: task list' },
  { ch: 'B', hint: 'Claude: background' },
  { ch: 'G', hint: 'Claude: edit in editor' }
];

/** After the common ones: the rest of the alphabet, then the symbols a terminal keyboard maps (Ctrl+[ is Esc). */
export const CTRL_SYMBOLS: readonly string[] = ['[', '\\', ']', '_'];

const CTRL_USAGE_KEY = 'beagle.mobile.ctrlUsage';
const CTRL_ALL: readonly string[] = [
  ...'ABCDEFGHIJKLMNOPQRSTUVWXYZ'.split(''),
  ...CTRL_SYMBOLS
];

/**
 * The menu: the common combinations (most used on this device first, the {@link CTRL_COMMON} order otherwise, a
 * clear lead needed to move — as the bar), then every other letter A–Z in order, then the symbols.
 */
export function ctrlMenu(usage: Partial<Record<string, number>> | null | undefined = null): { common: CtrlCombo[]; rest: CtrlCombo[] } {
  const byCh = new Map(CTRL_COMMON.map((c) => [c.ch, c]));
  const common = orderByUsage(usage, CTRL_COMMON.map((c) => c.ch)).map((ch) => byCh.get(ch)!);
  const rest = CTRL_ALL.filter((ch) => !byCh.has(ch)).map((ch) => ({ ch }));
  return { common, rest };
}

/** This device's Ctrl menu counts. */
export function loadCtrlUsage(storage: Pick<Storage, 'getItem'> | null = safeStorage()): Partial<Record<string, number>> {
  return loadUsage(CTRL_USAGE_KEY, CTRL_ALL, storage);
}

/** Counts one use of Ctrl+`ch` from the menu. */
export function recordCtrlUse(ch: string, storage: Pick<Storage, 'getItem' | 'setItem'> | null = safeStorage()): void {
  recordUse(CTRL_USAGE_KEY, CTRL_ALL, ch, storage);
}
