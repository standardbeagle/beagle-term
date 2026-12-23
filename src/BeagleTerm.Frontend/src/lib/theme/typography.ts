/**
 * Typography preferences and the tokens they drive.
 *
 * The counterpart to `slots.ts`: that file owns "what colour is this", this one owns "what does
 * text look like". Both end up as CSS custom properties on `:root`, so every component keeps
 * reading tokens and none of them learns that a preference exists.
 *
 * Two font roles, deliberately not one. The MONO family is load-bearing — terminal output,
 * command input, code, diffs and the phantom-completion mirror all depend on advance width being
 * uniform, and a proportional font there does not merely look wrong, it misaligns the caret and
 * the column arithmetic. The UI family is free: menus, labels and settings have no such
 * constraint. Offering a single "app font" would force the terminal to follow a choice that is
 * only safe for chrome.
 *
 * Pure and DOM-free apart from the explicit `apply*` functions, so the resolution rules are
 * testable without a browser.
 */

export interface Typography {
  /** Font stack for UI chrome — menus, labels, panels. Proportional is fine here. */
  uiFamily: string;
  /** Font stack for terminal, code, and the command input. MUST be monospaced. */
  monoFamily: string;
  /** Base UI size in px. Drives --font-size and everything sized in em off it. */
  uiSize: number;
  /** Terminal size in px, separate from the UI: a dense terminal beside readable chrome. */
  terminalSize: number;
  /** Terminal line height as a multiple. 1.0 is xterm's tightest and the historical default. */
  terminalLineHeight: number;
}

export const DEFAULT_TYPOGRAPHY: Typography = {
  // The system sans for chrome, as on the docs site and in its illustrations; terminal, code and
  // input stay monospace (monoFamily). The old all-monospace look is a choice: UI font › "Match
  // terminal font". A UI font the user picked is stored and is not affected by this default.
  uiFamily: "'Segoe UI', system-ui, -apple-system, 'Helvetica Neue', Arial, sans-serif",
  monoFamily: "'Cascadia Code', 'Consolas', 'Monaco', 'Courier New', monospace",
  uiSize: 14,
  terminalSize: 14,
  terminalLineHeight: 1.0
};

/**
 * Bounds. Not taste — these are the points where the app stops working: below the minimum the
 * terminal's column arithmetic and the settings screen's own controls become unusable, and above
 * the maximum a single terminal row stops fitting in a pane. Clamped rather than rejected so a
 * stored value from a future version can never leave the user with an unreadable UI and no way
 * to reach the control that fixes it.
 */
export const FONT_SIZE_MIN = 8;
export const FONT_SIZE_MAX = 32;
export const LINE_HEIGHT_MIN = 0.8;
export const LINE_HEIGHT_MAX = 2.5;

/**
 * Parse a stored numeric preference. Absent, blank and non-numeric values mean "use the default":
 * `Number(null)` and `Number('')` are 0, which `clampFontSize` would turn into the 8px minimum
 * for a setting the user never touched.
 */
export function parseStoredNumber(value: string | null | undefined, fallback: number): number {
  if (value == null || value.trim() === '') return fallback;
  const n = Number(value);
  return Number.isFinite(n) ? n : fallback;
}

export function clampFontSize(px: number): number {
  // NaN is not a magnitude, so it falls back; Infinity is one, so it clamps like anything else.
  // Number('') is 0 and Number('abc') is NaN, and stored preferences are strings, so both paths
  // are reachable from the database rather than only from a bug.
  if (Number.isNaN(px)) return DEFAULT_TYPOGRAPHY.uiSize;
  return Math.min(FONT_SIZE_MAX, Math.max(FONT_SIZE_MIN, Math.round(px)));
}

export function clampLineHeight(value: number): number {
  if (Number.isNaN(value)) return DEFAULT_TYPOGRAPHY.terminalLineHeight;
  return Math.min(LINE_HEIGHT_MAX, Math.max(LINE_HEIGHT_MIN, Math.round(value * 100) / 100));
}

/**
 * A font stack the user can pick. `stack` is what is actually applied — always with fallbacks,
 * so a family that is missing degrades to something sane instead of to the browser default.
 */
export interface FontChoice {
  id: string;
  label: string;
  stack: string;
  /** The family to probe for availability; the rest of the stack is fallback. */
  probe: string;
  mono: boolean;
}

/**
 * Curated stacks rather than an enumeration of installed fonts. `queryLocalFonts()` needs a
 * permission prompt and returns hundreds of families most of which are unusable for a terminal;
 * a short list of fonts that are actually good for this, plus a free-text field for anything
 * else, is more useful than a searchable list of everything. Availability is probed at runtime
 * (see `isFontAvailable`) so absent fonts can be shown as unavailable rather than silently
 * falling back to a stack that looks nothing like the label.
 */
export const MONO_FONTS: FontChoice[] = [
  // Stack must match DEFAULT_TYPOGRAPHY.monoFamily exactly: the settings screen matches the
  // stored stack against this list, so any difference shows a fresh install as "Custom".
  { id: 'cascadia-code', label: 'Cascadia Code', probe: 'Cascadia Code', mono: true,
    stack: "'Cascadia Code', 'Consolas', 'Monaco', 'Courier New', monospace" },
  { id: 'cascadia-mono', label: 'Cascadia Mono', probe: 'Cascadia Mono', mono: true,
    stack: "'Cascadia Mono', Consolas, monospace" },
  { id: 'consolas', label: 'Consolas', probe: 'Consolas', mono: true,
    stack: "Consolas, 'Cascadia Mono', monospace" },
  { id: 'jetbrains-mono', label: 'JetBrains Mono', probe: 'JetBrains Mono', mono: true,
    stack: "'JetBrains Mono', 'Cascadia Mono', Consolas, monospace" },
  { id: 'fira-code', label: 'Fira Code', probe: 'Fira Code', mono: true,
    stack: "'Fira Code', 'Cascadia Mono', Consolas, monospace" },
  { id: 'source-code-pro', label: 'Source Code Pro', probe: 'Source Code Pro', mono: true,
    stack: "'Source Code Pro', Consolas, monospace" },
  { id: 'ibm-plex-mono', label: 'IBM Plex Mono', probe: 'IBM Plex Mono', mono: true,
    stack: "'IBM Plex Mono', Consolas, monospace" },
  { id: 'courier-new', label: 'Courier New', probe: 'Courier New', mono: true,
    stack: "'Courier New', monospace" }
];

export const UI_FONTS: FontChoice[] = [
  // First entry is the shipped default: the interface follows the terminal font.
  { id: 'match-mono', label: 'Match terminal font', probe: 'Cascadia Code', mono: true,
    stack: "'Cascadia Code', 'Consolas', 'Monaco', 'Courier New', monospace" },
  { id: 'system', label: 'System UI', probe: 'Segoe UI', mono: false,
    stack: "'Segoe UI', system-ui, -apple-system, 'Helvetica Neue', Arial, sans-serif" },
  { id: 'inter', label: 'Inter', probe: 'Inter', mono: false,
    stack: "Inter, 'Segoe UI', system-ui, sans-serif" },
  { id: 'segoe', label: 'Segoe UI', probe: 'Segoe UI', mono: false,
    stack: "'Segoe UI', system-ui, sans-serif" },
  { id: 'arial', label: 'Arial', probe: 'Arial', mono: false,
    stack: 'Arial, Helvetica, sans-serif' },
];

/**
 * Whether a family is actually installed.
 *
 * `document.fonts.check` reports whether the family would be USED, so a missing family returns
 * false rather than quietly matching a fallback. Guarded for non-DOM (tests) and for browsers
 * without the API, where "assume available" is the right default: showing every font as missing
 * would be worse than showing one that silently falls back.
 */
export function isFontAvailable(family: string): boolean {
  if (typeof document === 'undefined' || !document.fonts?.check) return true;
  try {
    return document.fonts.check(`12px "${family}"`);
  } catch {
    return true;
  }
}

/** CSS custom properties for a typography setting. Pure — the caller decides where to put them. */
export function typographyTokens(t: Typography): Record<string, string> {
  return {
    '--font-ui': t.uiFamily,
    '--font-mono': t.monoFamily,
    '--font-size': `${t.uiSize}px`,
    // A space's width, for words laid out as separate boxes: 0.6em in a monospaced interface font.
    '--word-gap': /\bmonospace\s*$/.test(t.uiFamily) ? '0.6em' : '0.3em'
  };
}

export function applyTypographyToRoot(t: Typography): void {
  if (typeof document === 'undefined') return;
  const root = document.documentElement;
  for (const [name, value] of Object.entries(typographyTokens(t))) {
    root.style.setProperty(name, value);
  }
}
