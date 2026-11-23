// Intent-named color slots. Named by PURPOSE, never by color.
// Adding a slot here forces every theme to define it (see registry test).

export const THEME_SLOTS = [
  // Surfaces
  'surface-base', 'surface-raised', 'surface-overlay', 'surface-hover', 'surface-selected',
  // Text
  'text-primary', 'text-muted', 'text-subtle', 'text-on-accent',
  // Lines
  'border', 'border-strong', 'focus-ring',
  // Brand
  'accent', 'accent-hover', 'category-accent', 'accent-cyan',
  // Status intents (fg) + tints (-bg)
  'intent-error', 'intent-error-bg',
  'intent-warning', 'intent-warning-bg',
  'intent-success', 'intent-success-bg',
  'intent-info', 'intent-info-bg',
  // Diff (bg variants are alpha-carrying)
  'diff-added', 'diff-added-bg', 'diff-removed', 'diff-removed-bg',
  // Git status
  'git-modified', 'git-added', 'git-deleted', 'git-untracked', 'git-conflict',
  // Object types
  'obj-file', 'obj-dir', 'obj-process', 'obj-generic',
  // Translucent intents (store rgba()/#rrggbbaa)
  'scrim-overlay', 'focus-glow', 'surface-hover-scrim',
  // The mark drawn ON an attention fill (the needs orb's "!", the failed orb's "×", the count badge)
  'on-attention',
  // Terminal (xterm)
  'term-bg', 'term-fg', 'term-cursor', 'term-cursor-accent',
  'term-selection-bg', 'term-selection-fg',
  'ansi-black', 'ansi-red', 'ansi-green', 'ansi-yellow',
  'ansi-blue', 'ansi-magenta', 'ansi-cyan', 'ansi-white',
  'ansi-bright-black', 'ansi-bright-red', 'ansi-bright-green', 'ansi-bright-yellow',
  'ansi-bright-blue', 'ansi-bright-magenta', 'ansi-bright-cyan', 'ansi-bright-white',
] as const;

export type ThemeSlot = (typeof THEME_SLOTS)[number];

/** Every slot maps to a CSS color string (hex, #rrggbbaa, or rgba()). */
export type TokenMap = Record<ThemeSlot, string>;
