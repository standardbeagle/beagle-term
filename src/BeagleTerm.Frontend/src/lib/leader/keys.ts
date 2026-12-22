/**
 * The leader's keys: which physical keys select in the menu, what each costs to press, and how the
 * leader chord itself is recognised (docs/features/leader-key.md).
 *
 * Selectors are PHYSICAL keys (`KeyboardEvent.code`), never characters: the ease of a key is where
 * the finger is, and that is the same on QWERTY, AZERTY, QWERTZ or Dvorak. What the key is labelled
 * with is the layout's own character for that position (`navigator.keyboard.getLayoutMap()` where the
 * engine has it — Chromium, so WebView2 and Chrome; WebKitGTK and Safari fall back to US labels).
 *
 * Pure: no store, no DOM. Tested in keys.test.ts.
 */

/** The selector keys, by physical position, with the effort of pressing each from the home position. */
export interface SelectorKey {
  code: string;
  /** The character at this position on a US layout — the fallback label and the KDL spelling. */
  us: string;
  /** Lower is easier. Home row index fingers are 1.0. */
  effort: number;
  /** Which finger, for the cheat sheet's legend. */
  finger: 'index' | 'middle' | 'ring' | 'pinky';
  row: 'home' | 'top' | 'bottom';
}

/**
 * Effort per physical key. The order is the spec's: the home row first (a s d f j k l ;), then g h,
 * then the top and bottom rows nearest the home keys; strong fingers before weak ones. Left and right
 * twins cost the same, so the mnemonic decides between them. Q, P, Z, / and the number row are left
 * out: far reaches for weak fingers (the digits are fixed keys: desktop 1-9).
 */
export const SELECTOR_KEYS: readonly SelectorKey[] = [
  { code: 'KeyF', us: 'f', effort: 1.0, finger: 'index', row: 'home' },
  { code: 'KeyJ', us: 'j', effort: 1.0, finger: 'index', row: 'home' },
  { code: 'KeyD', us: 'd', effort: 1.1, finger: 'middle', row: 'home' },
  { code: 'KeyK', us: 'k', effort: 1.1, finger: 'middle', row: 'home' },
  { code: 'KeyS', us: 's', effort: 1.25, finger: 'ring', row: 'home' },
  { code: 'KeyL', us: 'l', effort: 1.25, finger: 'ring', row: 'home' },
  { code: 'KeyA', us: 'a', effort: 1.4, finger: 'pinky', row: 'home' },
  { code: 'Semicolon', us: ';', effort: 1.4, finger: 'pinky', row: 'home' },
  { code: 'KeyG', us: 'g', effort: 1.5, finger: 'index', row: 'home' },
  { code: 'KeyH', us: 'h', effort: 1.5, finger: 'index', row: 'home' },
  { code: 'KeyR', us: 'r', effort: 1.7, finger: 'index', row: 'top' },
  { code: 'KeyU', us: 'u', effort: 1.7, finger: 'index', row: 'top' },
  { code: 'KeyE', us: 'e', effort: 1.75, finger: 'middle', row: 'top' },
  { code: 'KeyI', us: 'i', effort: 1.75, finger: 'middle', row: 'top' },
  { code: 'KeyV', us: 'v', effort: 1.85, finger: 'index', row: 'bottom' },
  { code: 'KeyM', us: 'm', effort: 1.85, finger: 'index', row: 'bottom' },
  { code: 'KeyC', us: 'c', effort: 1.95, finger: 'middle', row: 'bottom' },
  { code: 'Comma', us: ',', effort: 1.95, finger: 'middle', row: 'bottom' },
  { code: 'KeyT', us: 't', effort: 2.0, finger: 'index', row: 'top' },
  { code: 'KeyY', us: 'y', effort: 2.0, finger: 'index', row: 'top' },
  { code: 'KeyW', us: 'w', effort: 2.1, finger: 'ring', row: 'top' },
  { code: 'KeyO', us: 'o', effort: 2.1, finger: 'ring', row: 'top' },
  { code: 'KeyB', us: 'b', effort: 2.25, finger: 'index', row: 'bottom' },
  { code: 'KeyN', us: 'n', effort: 2.25, finger: 'index', row: 'bottom' },
  { code: 'KeyX', us: 'x', effort: 2.4, finger: 'ring', row: 'bottom' },
  { code: 'Period', us: '.', effort: 2.4, finger: 'ring', row: 'bottom' },
];

const BY_CODE = new Map(SELECTOR_KEYS.map((k) => [k.code, k]));
const BY_US = new Map(SELECTOR_KEYS.map((k) => [k.us, k]));

/** One more key in the sequence costs this much on top of both keys' effort. */
export const NESTING_PENALTY = 0.6;

export function selectorKey(code: string): SelectorKey | undefined {
  return BY_CODE.get(code);
}

export function effortOf(code: string): number {
  return BY_CODE.get(code)?.effort ?? Number.POSITIVE_INFINITY;
}

/** The code of the key a KDL file or a test spells as its US character (`f`, `;`), else null. */
export function codeOfUsKey(ch: string): string | null {
  return BY_US.get(ch.toLowerCase())?.code ?? null;
}

/** A layout's labels: code → the character it types (`navigator.keyboard.getLayoutMap()`). */
export type LayoutLabels = ReadonlyMap<string, string>;

/** What to print on a selector key: the layout's character for that position, else the US one. */
export function keyLabel(code: string, layout?: LayoutLabels | null): string {
  const own = layout?.get(code);
  if (own && own.trim()) return own.length === 1 ? own.toLowerCase() : own;
  return BY_CODE.get(code)?.us ?? code;
}

/**
 * The code a KDL file means by a key it spells as a character: the position that types it on this
 * layout when the layout is known (an AZERTY user writes `a` and means their a), else the US position.
 */
export function codeOfTypedKey(ch: string, layout?: LayoutLabels | null): string | null {
  const c = ch.toLowerCase();
  if (layout) {
    for (const [code, label] of layout) {
      if (label.toLowerCase() === c && BY_CODE.has(code)) return code;
    }
  }
  return codeOfUsKey(c);
}

// ---------------------------------------------------------------------------
// The leader chord
// ---------------------------------------------------------------------------

export type LeaderChord = "ctrl+'" | 'ctrl+b' | 'ctrl+a' | 'ctrl+space' | 'ctrl+]' | 'off';

export const LEADER_CHORDS: readonly LeaderChord[] = ["ctrl+'", 'ctrl+b', 'ctrl+a', 'ctrl+space', 'ctrl+]', 'off'];

export function chordLabel(chord: LeaderChord): string {
  switch (chord) {
    case "ctrl+'": return "Ctrl+'";
    case 'ctrl+b': return 'Ctrl+B';
    case 'ctrl+a': return 'Ctrl+A';
    case 'ctrl+space': return 'Ctrl+Space';
    case 'ctrl+]': return 'Ctrl+]';
    default: return 'Off';
  }
}

/** The parts of a keydown the chord test reads, so tests need no DOM. */
export interface KeyFacts {
  key: string;
  code: string;
  ctrlKey: boolean;
  shiftKey: boolean;
  altKey: boolean;
  metaKey: boolean;
}

/**
 * True when `event` is the leader chord.
 *
 * Ctrl+' is matched on the PHYSICAL key first (`code === 'Quote'`, the key right of ; on a US board),
 * which is where it is on every layout's board even when that key types ä (German), ù (French) or ñ
 * (Spanish). The fallback is the CHARACTER: a layout whose apostrophe is elsewhere (German Shift+#,
 * Swiss, Nordic) still gets Ctrl+' where its own ' is, Shift included when the layout needs Shift for it.
 *
 * Alt is refused: Ctrl+Alt is AltGr on Windows, which types characters (Polish ą, German {), and Meta
 * is the macOS/Windows key — neither is the chord. On macOS the chord is Control, not Command.
 */
export function isLeaderChord(event: KeyFacts, chord: LeaderChord): boolean {
  if (chord === 'off' || !event.ctrlKey || event.altKey || event.metaKey) return false;
  const key = event.key.length === 1 ? event.key.toLowerCase() : event.key;
  switch (chord) {
    case "ctrl+'":
      if (event.code === 'Quote') return !event.shiftKey;
      return key === "'";
    case 'ctrl+a': return !event.shiftKey && key === 'a';
    case 'ctrl+b': return !event.shiftKey && key === 'b';
    case 'ctrl+space': return !event.shiftKey && (key === ' ' || event.code === 'Space');
    case 'ctrl+]': return !event.shiftKey && key === ']';
    default: return false;
  }
}

/** A key that is only a modifier, or a dead key mid-composition: neither selects nor cancels. */
export const LONE_MODIFIERS: ReadonlySet<string> = new Set([
  'Shift', 'Control', 'Alt', 'Meta', 'AltGraph', 'CapsLock', 'OS', 'Fn', 'Dead',
]);
