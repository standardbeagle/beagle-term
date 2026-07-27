# Light/Dark Theme System Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add OS-driven light/dark theme support to the BeagleTerm frontend via intent-named semantic color slots, one TS definition file per theme, and a runtime store that re-themes the DOM, xterm terminals, and CodeMirror live.

**Architecture:** Each theme is a flat TS object mapping every slot → color. A `theme.svelte.ts` store applies the active theme's tokens to `document.documentElement` as `--<slot>` CSS custom properties (the DOM + migrated colors follow automatically) and hands the same tokens to xterm (via a live-terminal registry) and CodeMirror (via a Compartment). The active theme is chosen by `prefers-color-scheme` (default dark unless the OS explicitly reports light) and re-applied live on OS change. Legacy `:root` variables become aliases of intent slots so the existing app is theme-aware before any color migration; the ~586 hardcoded literals are then migrated to slots in reviewable batches.

**Tech Stack:** Svelte 5 runes, TypeScript, xterm.js v6 (`@xterm/xterm`), CodeMirror 6 (`@codemirror/*`), Vite, Playwright (E2E), Photino.NET / WebView2 (production host).

**Spec:** `docs/superpowers/specs/2026-06-03-theme-system-design.md`

**Working directory for all frontend paths:** `src/BeagleTerm.Frontend/`

**Verification commands (frontend):**
- Type/compile check: `pnpm --dir src/BeagleTerm.Frontend check` (svelte-check)
- Build: `pnpm --dir src/BeagleTerm.Frontend build`
- The Vite dev server + agnt proxy are already running (`frontend` proc, `frontend-proxy`). Use agnt `proc {action:"output", id:"frontend"}` to read compile output and agnt `proxy`/`screenshot` for visual checks — do NOT start a second dev server.

---

## File Structure

**New files (theme system):**
- `src/lib/theme/slots.ts` — slot-name union `ThemeSlot`, `TokenMap` type, `THEME_SLOTS` array (runtime list of every slot), and `XtermTheme` mapping helper input type.
- `src/lib/theme/themes/dark.ts` — `darkTheme: Theme` (current palette, verbatim).
- `src/lib/theme/themes/light.ts` — `lightTheme: Theme` (VS Code Light+ basis).
- `src/lib/theme/registry.ts` — `THEMES`, `themeById()`, `themeByAppearance()`, `Theme`/`Appearance` types.
- `src/lib/theme/theme.svelte.ts` — the runtime store (apply, OS detection, live re-theme, terminal registry, xterm + CodeMirror integration).
- `src/lib/theme/theme.svelte.test.ts` — unit tests (slot completeness, default rule, xterm mapping).

**Modified files:**
- `src/styles/global.css` — add intent-slot fallback block (dark values) + legacy aliases.
- `src/main.ts` — initialize the theme store before `mount()`.
- `src/lib/utils/pty-setup.ts` — replace `PTY_THEME` literal with `getXtermTheme()`; register/unregister terminal in the theme registry.
- `src/lib/components/PtyTerminal.svelte` — route through `createPtyInstance`, delete the inline theme object.
- `src/lib/components/FileEditor.svelte` — Compartment-wrapped editor theme, light theme from tokens, reconfigure on change.
- ~59 `.svelte` files under `src/lib/components/**` — migrate hardcoded hex → `var(--slot)` (batched).
- `tests/playwright/tests/theme.spec.ts` (new) — E2E light/dark.
- `CLAUDE.md` — short "Theming" section.

---

## Task 1: Slot taxonomy and types

**Files:**
- Create: `src/BeagleTerm.Frontend/src/lib/theme/slots.ts`

- [ ] **Step 1: Write `slots.ts`**

```ts
// src/lib/theme/slots.ts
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
  'accent', 'accent-hover',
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
```

- [ ] **Step 2: Type-check**

Run: `pnpm --dir src/BeagleTerm.Frontend check`
Expected: PASS (no references yet; file compiles).

- [ ] **Step 3: Commit**

```bash
git add src/BeagleTerm.Frontend/src/lib/theme/slots.ts
git commit -m "feat(theme): define intent-based theme slots"
```

---

## Task 2: Registry types and the dark theme

**Files:**
- Create: `src/BeagleTerm.Frontend/src/lib/theme/registry.ts`
- Create: `src/BeagleTerm.Frontend/src/lib/theme/themes/dark.ts`

- [ ] **Step 1: Write `registry.ts` types + container**

```ts
// src/lib/theme/registry.ts
import type { TokenMap } from './slots';
import { darkTheme } from './themes/dark';
import { lightTheme } from './themes/light';

export type Appearance = 'dark' | 'light';

export interface Theme {
  id: string;
  label: string;
  appearance: Appearance;
  tokens: TokenMap;
}

export const THEMES: Theme[] = [darkTheme, lightTheme];

export function themeById(id: string): Theme | undefined {
  return THEMES.find((t) => t.id === id);
}

export function themeByAppearance(appearance: Appearance): Theme {
  return THEMES.find((t) => t.appearance === appearance) ?? darkTheme;
}
```

- [ ] **Step 2: Write `themes/dark.ts` (current palette, verbatim)**

```ts
// src/lib/theme/themes/dark.ts
import type { Theme } from '../registry';

export const darkTheme: Theme = {
  id: 'dark',
  label: 'Dark',
  appearance: 'dark',
  tokens: {
    'surface-base': '#1e1e1e',
    'surface-raised': '#252526',
    'surface-overlay': '#2d2d30',
    'surface-hover': '#3e3e42',
    'surface-selected': '#37373d',
    'text-primary': '#d4d4d4',
    'text-muted': '#808080',
    'text-subtle': '#6a6a6a',
    'text-on-accent': '#ffffff',
    'border': '#3e3e42',
    'border-strong': '#4e4e52',
    'focus-ring': '#569cd6',
    'accent': '#569cd6',
    'accent-hover': '#6cb0e6',
    'intent-error': '#f44747',
    'intent-error-bg': '#5a1d1d',
    'intent-warning': '#dcdcaa',
    'intent-warning-bg': '#4d4a2a',
    'intent-success': '#4ec9b0',
    'intent-success-bg': '#1d3d37',
    'intent-info': '#569cd6',
    'intent-info-bg': '#1d3047',
    'diff-added': '#2ea043',
    'diff-added-bg': '#2ea04380',
    'diff-removed': '#f85149',
    'diff-removed-bg': '#f8514980',
    'git-modified': '#dcdcaa',
    'git-added': '#4ec9b0',
    'git-deleted': '#f44747',
    'git-untracked': '#808080',
    'git-conflict': '#ce9178',
    'obj-file': '#4ec9b0',
    'obj-dir': '#569cd6',
    'obj-process': '#ce9178',
    'obj-generic': '#d4d4d4',
    'scrim-overlay': 'rgba(0, 0, 0, 0.6)',
    'focus-glow': 'rgba(86, 156, 214, 0.4)',
    'surface-hover-scrim': 'rgba(255, 255, 255, 0.06)',
    'term-bg': '#1e1e1e',
    'term-fg': '#d4d4d4',
    'term-cursor': '#d4d4d4',
    'term-cursor-accent': '#1e1e1e',
    'term-selection-bg': '#569cd6',
    'term-selection-fg': '#d4d4d4',
    'ansi-black': '#1e1e1e',
    'ansi-red': '#f44747',
    'ansi-green': '#4ec9b0',
    'ansi-yellow': '#dcdcaa',
    'ansi-blue': '#569cd6',
    'ansi-magenta': '#c586c0',
    'ansi-cyan': '#4ec9b0',
    'ansi-white': '#d4d4d4',
    'ansi-bright-black': '#6a6a6a',
    'ansi-bright-red': '#f44747',
    'ansi-bright-green': '#4ec9b0',
    'ansi-bright-yellow': '#dcdcaa',
    'ansi-bright-blue': '#569cd6',
    'ansi-bright-magenta': '#c586c0',
    'ansi-bright-cyan': '#4ec9b0',
    'ansi-bright-white': '#ffffff',
  },
};
```

- [ ] **Step 2b: Stub `themes/light.ts` so the import resolves (filled in Task 3)**

```ts
// src/BeagleTerm.Frontend/src/lib/theme/themes/light.ts
import type { Theme } from '../registry';
import { darkTheme } from './dark';

// TEMPORARY stub: real Light+ values land in Task 3. Cloning dark keeps the
// TokenMap complete so the project compiles between tasks.
export const lightTheme: Theme = {
  id: 'light',
  label: 'Light',
  appearance: 'light',
  tokens: { ...darkTheme.tokens },
};
```

- [ ] **Step 3: Type-check**

Run: `pnpm --dir src/BeagleTerm.Frontend check`
Expected: PASS. If `TokenMap` is missing any slot, svelte-check reports the missing key — add it.

- [ ] **Step 4: Commit**

```bash
git add src/BeagleTerm.Frontend/src/lib/theme/registry.ts src/BeagleTerm.Frontend/src/lib/theme/themes/
git commit -m "feat(theme): registry + dark theme from current palette"
```

---

## Task 3: Light theme (VS Code Light+ basis)

**Files:**
- Modify: `src/BeagleTerm.Frontend/src/lib/theme/themes/light.ts` (replace the stub)

- [ ] **Step 1: Replace the stub with real Light+ values**

```ts
// src/BeagleTerm.Frontend/src/lib/theme/themes/light.ts
import type { Theme } from '../registry';

export const lightTheme: Theme = {
  id: 'light',
  label: 'Light',
  appearance: 'light',
  tokens: {
    'surface-base': '#ffffff',
    'surface-raised': '#f3f3f3',
    'surface-overlay': '#ffffff',
    'surface-hover': '#e8e8e8',
    'surface-selected': '#e4e6f1',
    'text-primary': '#1e1e1e',
    'text-muted': '#616161',
    'text-subtle': '#8c8c8c',
    'text-on-accent': '#ffffff',
    'border': '#d4d4d4',
    'border-strong': '#bcbcbc',
    'focus-ring': '#0066b8',
    'accent': '#0066b8',
    'accent-hover': '#005299',
    'intent-error': '#cd3131',
    'intent-error-bg': '#fbe9e9',
    'intent-warning': '#bf8803',
    'intent-warning-bg': '#fdf6e3',
    'intent-success': '#107c10',
    'intent-success-bg': '#e6f4e6',
    'intent-info': '#0066b8',
    'intent-info-bg': '#e7f1fb',
    'diff-added': '#1a7f37',
    'diff-added-bg': '#aceebb80',
    'diff-removed': '#cf222e',
    'diff-removed-bg': '#ffcecb80',
    'git-modified': '#bf8803',
    'git-added': '#107c10',
    'git-deleted': '#cd3131',
    'git-untracked': '#616161',
    'git-conflict': '#b5500f',
    'obj-file': '#107c10',
    'obj-dir': '#0066b8',
    'obj-process': '#b5500f',
    'obj-generic': '#1e1e1e',
    'scrim-overlay': 'rgba(0, 0, 0, 0.35)',
    'focus-glow': 'rgba(0, 102, 184, 0.35)',
    'surface-hover-scrim': 'rgba(0, 0, 0, 0.05)',
    'term-bg': '#ffffff',
    'term-fg': '#1e1e1e',
    'term-cursor': '#1e1e1e',
    'term-cursor-accent': '#ffffff',
    'term-selection-bg': '#add6ff',
    'term-selection-fg': '#1e1e1e',
    'ansi-black': '#1e1e1e',
    'ansi-red': '#cd3131',
    'ansi-green': '#107c10',
    'ansi-yellow': '#bf8803',
    'ansi-blue': '#0066b8',
    'ansi-magenta': '#bc05bc',
    'ansi-cyan': '#0598bc',
    'ansi-white': '#555555',
    'ansi-bright-black': '#8c8c8c',
    'ansi-bright-red': '#cd3131',
    'ansi-bright-green': '#107c10',
    'ansi-bright-yellow': '#bf8803',
    'ansi-bright-blue': '#0066b8',
    'ansi-bright-magenta': '#bc05bc',
    'ansi-bright-cyan': '#0598bc',
    'ansi-bright-white': '#1e1e1e',
  },
};
```

- [ ] **Step 2: Type-check**

Run: `pnpm --dir src/BeagleTerm.Frontend check`
Expected: PASS.

- [ ] **Step 3: Commit**

```bash
git add src/BeagleTerm.Frontend/src/lib/theme/themes/light.ts
git commit -m "feat(theme): light theme (VS Code Light+ basis)"
```

---

## Task 4: Registry completeness test

**Files:**
- Create: `src/BeagleTerm.Frontend/src/lib/theme/theme.svelte.test.ts`

- [ ] **Step 1: Write the failing test (slot completeness)**

```ts
// src/BeagleTerm.Frontend/src/lib/theme/theme.svelte.test.ts
import { describe, it, expect } from 'vitest';
import { THEME_SLOTS } from './slots';
import { THEMES } from './registry';

describe('theme registry', () => {
  it('every theme defines every slot, no extras', () => {
    for (const theme of THEMES) {
      const keys = Object.keys(theme.tokens).sort();
      const slots = [...THEME_SLOTS].sort();
      expect(keys, `theme "${theme.id}" slot set`).toEqual(slots);
    }
  });

  it('has exactly one theme per appearance', () => {
    expect(THEMES.filter((t) => t.appearance === 'dark')).toHaveLength(1);
    expect(THEMES.filter((t) => t.appearance === 'light')).toHaveLength(1);
  });
});
```

- [ ] **Step 2: Run the test**

Run: `pnpm --dir src/BeagleTerm.Frontend test src/lib/theme/theme.svelte.test.ts` (the `test` script is `vitest run`)
Expected: PASS (Tasks 2–3 already satisfy it). If a slot is missing/extra in either theme, fix the theme file, not the test.

- [ ] **Step 3: Commit**

```bash
git add src/BeagleTerm.Frontend/src/lib/theme/theme.svelte.test.ts
git commit -m "test(theme): assert every theme defines every slot"
```

---

## Task 5: Theme store — apply, detect, xterm mapping

**Files:**
- Create: `src/BeagleTerm.Frontend/src/lib/theme/theme.svelte.ts`
- Modify: `src/BeagleTerm.Frontend/src/lib/theme/theme.svelte.test.ts` (add cases)

- [ ] **Step 1: Write `theme.svelte.ts`**

```ts
// src/BeagleTerm.Frontend/src/lib/theme/theme.svelte.ts
import type { Terminal, ITheme } from '@xterm/xterm';
import { THEME_SLOTS, type TokenMap } from './slots';
import { THEMES, themeById, themeByAppearance, type Theme } from './registry';

/** Build an xterm ITheme from a token map. Pure — also used in tests. */
export function tokensToXterm(tokens: TokenMap): ITheme {
  return {
    background: tokens['term-bg'],
    foreground: tokens['term-fg'],
    cursor: tokens['term-cursor'],
    cursorAccent: tokens['term-cursor-accent'],
    selectionBackground: tokens['term-selection-bg'],
    selectionForeground: tokens['term-selection-fg'],
    black: tokens['ansi-black'],
    red: tokens['ansi-red'],
    green: tokens['ansi-green'],
    yellow: tokens['ansi-yellow'],
    blue: tokens['ansi-blue'],
    magenta: tokens['ansi-magenta'],
    cyan: tokens['ansi-cyan'],
    white: tokens['ansi-white'],
    brightBlack: tokens['ansi-bright-black'],
    brightRed: tokens['ansi-bright-red'],
    brightGreen: tokens['ansi-bright-green'],
    brightYellow: tokens['ansi-bright-yellow'],
    brightBlue: tokens['ansi-bright-blue'],
    brightMagenta: tokens['ansi-bright-magenta'],
    brightCyan: tokens['ansi-bright-cyan'],
    brightWhite: tokens['ansi-bright-white'],
  };
}

/**
 * Pick the initial appearance. Default DARK unless the OS explicitly reports
 * a light preference (no-preference is indistinguishable from light via the
 * dark query alone, so probe the light query). SSR-safe guard for tests.
 */
export function detectAppearance(): 'dark' | 'light' {
  if (typeof window === 'undefined' || !window.matchMedia) return 'dark';
  return window.matchMedia('(prefers-color-scheme: light)').matches ? 'light' : 'dark';
}

function createThemeStore() {
  let active = $state<Theme>(themeByAppearance(detectAppearance()));
  const liveTerminals = new Set<Terminal>();
  // Listeners for non-terminal JS surfaces (e.g. CodeMirror) to react to changes.
  const changeListeners = new Set<(theme: Theme) => void>();

  function applyToRoot(theme: Theme): void {
    if (typeof document === 'undefined') return;
    const root = document.documentElement;
    for (const slot of THEME_SLOTS) {
      root.style.setProperty(`--${slot}`, theme.tokens[slot]);
    }
    root.dataset.appearance = theme.appearance;
  }

  function applyToTerminals(theme: Theme): void {
    const xterm = tokensToXterm(theme.tokens);
    for (const term of liveTerminals) {
      term.options.theme = xterm;
    }
  }

  function setActive(theme: Theme): void {
    active = theme;
    applyToRoot(theme);
    applyToTerminals(theme);
    for (const fn of changeListeners) fn(theme);
  }

  return {
    get current(): Theme {
      return active;
    },
    /** Call once before mount(). Applies the OS-derived theme and starts the listener. */
    init(): void {
      setActive(themeByAppearance(detectAppearance()));
      if (typeof window !== 'undefined' && window.matchMedia) {
        const onChange = () => setActive(themeByAppearance(detectAppearance()));
        // Listen to both queries so any OS transition re-evaluates.
        window.matchMedia('(prefers-color-scheme: light)').addEventListener('change', onChange);
        window.matchMedia('(prefers-color-scheme: dark)').addEventListener('change', onChange);
      }
    },
    /** Future manual override hook (no UI in this effort). */
    setTheme(id: string): void {
      const t = themeById(id);
      if (t) setActive(t);
    },
    getXtermTheme(): ITheme {
      return tokensToXterm(active.tokens);
    },
    /** Register a live terminal so it re-themes on change. Returns an unregister fn. */
    registerTerminal(term: Terminal): () => void {
      liveTerminals.add(term);
      term.options.theme = tokensToXterm(active.tokens);
      return () => liveTerminals.delete(term);
    },
    /** Subscribe a JS surface (CodeMirror) to theme changes. Returns unsubscribe. */
    onChange(fn: (theme: Theme) => void): () => void {
      changeListeners.add(fn);
      return () => changeListeners.delete(fn);
    },
  };
}

export const themeStore = createThemeStore();
export { THEMES };
```

- [ ] **Step 2: Add store unit tests**

Append to `theme.svelte.test.ts`:

```ts
import { tokensToXterm } from './theme.svelte';
import { darkTheme } from './themes/dark';

describe('tokensToXterm', () => {
  it('maps all 16 ANSI + chrome colors', () => {
    const t = tokensToXterm(darkTheme.tokens);
    expect(t.background).toBe('#1e1e1e');
    expect(t.foreground).toBe('#d4d4d4');
    expect(t.brightWhite).toBe('#ffffff');
    // No undefined fields
    for (const v of Object.values(t)) expect(v).toBeTypeOf('string');
  });
});
```

- [ ] **Step 3: Run the tests**

Run: `pnpm --dir src/BeagleTerm.Frontend test src/lib/theme/theme.svelte.test.ts`
Expected: PASS.

- [ ] **Step 4: Commit**

```bash
git add src/BeagleTerm.Frontend/src/lib/theme/theme.svelte.ts src/BeagleTerm.Frontend/src/lib/theme/theme.svelte.test.ts
git commit -m "feat(theme): runtime store with OS detection, root apply, xterm mapping"
```

---

## Task 6: Wire CSS fallbacks + legacy aliases + init

**Files:**
- Modify: `src/BeagleTerm.Frontend/src/styles/global.css:1-50`
- Modify: `src/BeagleTerm.Frontend/src/main.ts`

- [ ] **Step 1: Replace the `:root` block in `global.css`**

Replace lines 1–50 (the existing `:root { ... }`) with: intent-slot fallbacks (dark values, so pre-mount paint is correct and runtime overrides them) **plus** legacy-name aliases so existing `var(--bg-primary)`-style usages immediately follow the theme. Keep the non-color tokens (fonts, spacing, radius, scrollbar widths) unchanged.

```css
:root {
  /* === Intent slots (fallback = dark; theme store overrides at runtime) === */
  --surface-base: #1e1e1e;
  --surface-raised: #252526;
  --surface-overlay: #2d2d30;
  --surface-hover: #3e3e42;
  --surface-selected: #37373d;
  --text-primary: #d4d4d4;
  --text-muted: #808080;
  --text-subtle: #6a6a6a;
  --text-on-accent: #ffffff;
  --border: #3e3e42;
  --border-strong: #4e4e52;
  --focus-ring: #569cd6;
  --accent: #569cd6;
  --accent-hover: #6cb0e6;
  --intent-error: #f44747;
  --intent-error-bg: #5a1d1d;
  --intent-warning: #dcdcaa;
  --intent-warning-bg: #4d4a2a;
  --intent-success: #4ec9b0;
  --intent-success-bg: #1d3d37;
  --intent-info: #569cd6;
  --intent-info-bg: #1d3047;
  --diff-added: #2ea043;
  --diff-added-bg: #2ea04380;
  --diff-removed: #f85149;
  --diff-removed-bg: #f8514980;
  --git-modified: #dcdcaa;
  --git-added: #4ec9b0;
  --git-deleted: #f44747;
  --git-untracked: #808080;
  --git-conflict: #ce9178;
  --obj-file: #4ec9b0;
  --obj-dir: #569cd6;
  --obj-process: #ce9178;
  --obj-generic: #d4d4d4;
  --scrim-overlay: rgba(0, 0, 0, 0.6);
  --focus-glow: rgba(86, 156, 214, 0.4);
  --surface-hover-scrim: rgba(255, 255, 255, 0.06);

  /* === Legacy aliases → intent slots (remove as components migrate) === */
  --bg-primary: var(--surface-base);
  --bg-secondary: var(--surface-raised);
  --bg-tertiary: var(--surface-overlay);
  --bg-hover: var(--surface-hover);
  --fg-primary: var(--text-primary);
  --fg-secondary: var(--text-muted);
  --fg-muted: var(--text-subtle);
  --accent-blue: var(--accent);
  --accent-green: var(--intent-success);
  --accent-yellow: var(--intent-warning);
  --accent-orange: var(--obj-process);
  --accent-red: var(--intent-error);
  --accent-purple: var(--ansi-magenta);
  --stdout: var(--text-primary);
  --stderr: var(--intent-error);
  --warning: var(--intent-warning);
  --verbose: var(--text-muted);
  --debug: var(--text-subtle);
  --info: var(--intent-info);
  --obj-file: var(--obj-file);
  --obj-dir: var(--obj-dir);
  --obj-process: var(--obj-process);
  --obj-generic: var(--obj-generic);
  --border-color: var(--border);
  --scrollbar-thumb: var(--border-strong);
  --scrollbar-thumb-hover: #5e5e62;

  /* === Non-color tokens (unchanged, not theme-dependent) === */
  --font-mono: 'Cascadia Code', 'Consolas', 'Monaco', 'Courier New', monospace;
  --font-size: 14px;
  --line-height: 1.5;
  --spacing-xs: 4px;
  --spacing-sm: 8px;
  --spacing-md: 16px;
  --spacing-lg: 24px;
  --border-radius: 4px;
  --scrollbar-width: 10px;
}
```

Note: `--ansi-magenta` is set by the theme store at runtime, but is NOT in this fallback block — add `--ansi-magenta: #c586c0;` to the intent-slot fallback section so the `--accent-purple` alias resolves before mount. (Self-review: do not leave a dangling `var()`.)

- [ ] **Step 2: Initialize the store in `main.ts` before mount**

```ts
// src/BeagleTerm.Frontend/src/main.ts
import { mount } from 'svelte';
import App from './App.svelte';
import { themeStore } from '$lib/theme/theme.svelte';

themeStore.init(); // apply OS-derived theme to :root before first paint

const app = mount(App, {
  target: document.getElementById('app')!
});

export default app;
```

- [ ] **Step 3: Type-check + visual smoke**

Run: `pnpm --dir src/BeagleTerm.Frontend check`
Expected: PASS.
Then via agnt: `proc {action:"output", id:"frontend"}` (no compile errors), `screenshot` the app — dark mode must look IDENTICAL to before (this is a refactor). To confirm light works, in the dev browser use the proxy to emulate: open DevTools rendering or temporarily call `themeStore.setTheme('light')` from `proxy exec` and screenshot.

- [ ] **Step 4: Commit**

```bash
git add src/BeagleTerm.Frontend/src/styles/global.css src/BeagleTerm.Frontend/src/main.ts
git commit -m "feat(theme): intent-slot CSS fallbacks, legacy aliases, init on boot"
```

---

## Task 7: Terminal registry + unify the two creation sites

**Files:**
- Modify: `src/BeagleTerm.Frontend/src/lib/utils/pty-setup.ts:12-99`
- Modify: `src/BeagleTerm.Frontend/src/lib/components/PtyTerminal.svelte:186-240`

- [ ] **Step 1: In `pty-setup.ts`, replace `PTY_THEME` literal with the store theme + register the terminal**

Delete the `PTY_THEME` object (lines 12–35). In `createPtyInstance`, import the store, use `themeStore.getXtermTheme()` for the `theme` option, register the terminal, and unregister in `dispose`:

```ts
// top of pty-setup.ts
import { themeStore } from '$lib/theme/theme.svelte';

// inside createPtyInstance, replace `theme: PTY_THEME,` with:
    theme: themeStore.getXtermTheme(),

// after `terminal.open(container);` add:
  const unregisterTheme = themeStore.registerTerminal(terminal);

// in the returned dispose():
    dispose: () => {
      unregisterTheme();
      disposeTestExposure();
      terminal.dispose();
    }
```

If any other module imports `PTY_THEME`, update it to call `themeStore.getXtermTheme()`. (Grep first: `git grep -n "PTY_THEME" src/BeagleTerm.Frontend/src`.)

- [ ] **Step 2: Route `PtyTerminal.svelte` through `createPtyInstance`**

In `PtyTerminal.svelte` `onMount` (lines 186–240), replace the direct `new Terminal({ ... theme: {<inline literal>} ... })` construction and its addon loading with a `createPtyInstance(container, keyEventHandler)` call (mirroring `InlinePtyTerminal.svelte:227`). Delete the inline `theme: { ... }` object entirely. Keep `PtyTerminal`'s existing key-event handler logic by passing it as the `keyEventHandler` argument. Use the returned `pty.terminal` and `pty.serializeAddon`; call `pty.dispose()` in the cleanup return (which now unregisters the theme). This satisfies `uniform-pty-behavior` (one terminal palette + one re-theme path).

- [ ] **Step 3: Type-check + runtime verify both PTY surfaces**

Run: `pnpm --dir src/BeagleTerm.Frontend check`
Expected: PASS.
Via agnt: open an inline PTY and a fullscreen PTY; `proxy exec` `themeStore.setTheme('light')`, screenshot both — both terminals must repaint to light; `setTheme('dark')` returns both to the original look.

- [ ] **Step 4: Commit**

```bash
git add src/BeagleTerm.Frontend/src/lib/utils/pty-setup.ts src/BeagleTerm.Frontend/src/lib/components/PtyTerminal.svelte
git commit -m "feat(theme): live-terminal registry; unify PTY creation on createPtyInstance"
```

---

## Task 8: CodeMirror theme via Compartment

**Files:**
- Modify: `src/BeagleTerm.Frontend/src/lib/components/FileEditor.svelte`
- Create: `src/BeagleTerm.Frontend/src/lib/theme/codemirror-theme.ts`

- [ ] **Step 1: Write `codemirror-theme.ts` (light + dark editor themes from tokens)**

```ts
// src/BeagleTerm.Frontend/src/lib/theme/codemirror-theme.ts
import { EditorView } from '@codemirror/view';
import type { Extension } from '@codemirror/state';
import { oneDark } from '@codemirror/theme-one-dark';
import type { Theme } from './registry';

/** A light EditorView theme built from intent tokens. */
function lightEditorTheme(t: Theme): Extension {
  const c = t.tokens;
  return EditorView.theme(
    {
      '&': { color: c['text-primary'], backgroundColor: c['surface-base'] },
      '.cm-content': { caretColor: c['text-primary'] },
      '.cm-cursor, .cm-dropCursor': { borderLeftColor: c['text-primary'] },
      '.cm-gutters': {
        backgroundColor: c['surface-raised'],
        color: c['text-subtle'],
        border: 'none',
      },
      '.cm-activeLine': { backgroundColor: c['surface-hover-scrim'] },
      '.cm-activeLineGutter': { backgroundColor: c['surface-hover'] },
      '.cm-selectionBackground, &.cm-focused .cm-selectionBackground, ::selection': {
        backgroundColor: c['term-selection-bg'],
      },
      '.cm-searchMatch': { backgroundColor: c['intent-warning-bg'] },
    },
    { dark: false }
  );
}

/** Pick the editor theme extension for the active app theme. */
export function editorThemeFor(theme: Theme): Extension {
  return theme.appearance === 'dark' ? oneDark : lightEditorTheme(theme);
}
```

- [ ] **Step 2: In `FileEditor.svelte`, introduce a Compartment and reconfigure on change**

Replace the bare `import { oneDark } from '@codemirror/theme-one-dark'` (line 9) wiring with a themeable compartment:

```ts
// FileEditor.svelte <script> additions
import { Compartment } from '@codemirror/state';
import { themeStore } from '$lib/theme/theme.svelte';
import { editorThemeFor } from '$lib/theme/codemirror-theme';

const themeCompartment = new Compartment();
let unsubTheme: (() => void) | null = null;
```

In the extensions array passed to `EditorState.create`, replace `oneDark` with:
```ts
  themeCompartment.of(editorThemeFor(themeStore.current)),
```

After the `EditorView` is created (call the var `view`), subscribe to theme changes and reconfigure; unsubscribe on destroy (per cleanup-on-destroy rule):
```ts
  unsubTheme = themeStore.onChange((theme) => {
    view.dispatch({ effects: themeCompartment.reconfigure(editorThemeFor(theme)) });
  });
```
In `onDestroy` (or the `onMount` cleanup return): `unsubTheme?.();`

- [ ] **Step 3: Type-check + runtime verify**

Run: `pnpm --dir src/BeagleTerm.Frontend check`
Expected: PASS.
Via agnt: open a file in FileEditor (`/view` or editor command), `proxy exec` `themeStore.setTheme('light')`, screenshot — editor switches to light syntax theme; `setTheme('dark')` returns to oneDark.

- [ ] **Step 4: Commit**

```bash
git add src/BeagleTerm.Frontend/src/lib/theme/codemirror-theme.ts src/BeagleTerm.Frontend/src/lib/components/FileEditor.svelte
git commit -m "feat(theme): CodeMirror light theme + Compartment reconfigure on theme change"
```

---

## Migration tasks (Tasks 9–13): hardcoded hex → slots

Each migration task follows the **same procedure**. The canonical mapping table is below; apply it property-sensitively. For any literal NOT in the table, ADD a slot to `slots.ts` + both theme files (and the `global.css` fallback) — never invent a one-off color inline.

**Canonical hex → slot map** (dark-value keyed; property context disambiguates):

| Literal (dark) | Slot | Notes |
|---|---|---|
| `#1e1e1e` | `surface-base` (bg) / `term-bg` | terminal contexts → term-bg |
| `#252526` | `surface-raised` | panels |
| `#2d2d30` | `surface-overlay` | dialogs/popups |
| `#3e3e42` | `surface-hover` (background) / `border` (border) | property decides |
| `#37373d` | `surface-selected` | |
| `#d4d4d4` | `text-primary` | |
| `#808080` | `text-muted` | |
| `#6a6a6a` | `text-subtle` | |
| `#569cd6` | `accent` (chrome) / `intent-info` (status) | |
| `#4ec9b0` | `intent-success` / `obj-file` | green |
| `#dcdcaa` | `intent-warning` / `git-modified` | yellow |
| `#ce9178` | `obj-process` / `git-conflict` | orange |
| `#f44747` | `intent-error` | red |
| `#c586c0` | `ansi-magenta` | purple |
| `#dc2626`, `#f48080`, other reds | `intent-error` | unify to error |
| `#2ea043` / `#2ea04380` | `diff-added` / `diff-added-bg` | alpha → -bg |
| `#f85149` / `#f8514980` | `diff-removed` / `diff-removed-bg` | alpha → -bg |
| `rgba(0,0,0,.4–.7)` overlays | `scrim-overlay` | |
| `rgba(<accent>,…)` focus glows | `focus-glow` | |
| `rgba(255,255,255,.0x)` hovers | `surface-hover-scrim` | |

**Per-task procedure** (`<AREA>` and file list differ per task):
- [ ] **Step 1: Inventory** — `git grep -n -E "#[0-9a-fA-F]{3,8}|rgba\(" <files>` to list every literal in scope.
- [ ] **Step 2: Replace** each literal with `var(--<slot>)` per the table. For alpha applied over a themed base where a static alpha token does not fit, use `color-mix(in srgb, var(--<slot>) <pct>%, transparent)`. If a literal has no matching intent, add a slot (update `slots.ts`, `dark.ts`, `light.ts`, and the `global.css` fallback) before using it.
- [ ] **Step 3: Type/compile check** — `pnpm --dir src/BeagleTerm.Frontend check`; read `proc {id:"frontend"}` output for errors.
- [ ] **Step 4: Visual verify both modes** — via agnt, screenshot the affected screens in dark (must match pre-migration) and after `themeStore.setTheme('light')` (must be legible: no dark-on-dark / light-on-light). Re-run the registry test: `pnpm --dir src/BeagleTerm.Frontend test src/lib/theme`.
- [ ] **Step 5: Commit** — `git commit -m "refactor(theme): migrate <AREA> colors to intent slots"`.

### Task 9: Shell & chrome
Files: `App.svelte`, `StatusBar.svelte`, `DesktopSidebar.svelte`, `BackgroundSidebar.svelte`, `ProcessTaskbar.svelte`, `CommandInput.svelte`, `Terminal.svelte`, `OverlayStack.svelte`, `OutputBlock.svelte`, `ExecutionBlock.svelte`, `XtermSnapshotBlock.svelte`.

### Task 10: Dialogs & overlays
Files: `AuthDialog.svelte`, `PermissionDialog.svelte`, `QuestionDialog.svelte`, `AttachSessionDialog.svelte`, `ConnectionEditor.svelte`, `ConnectionPicker.svelte`, `ConnectionAutocomplete.svelte`, `ConnectionDoctor.svelte`, `ContextMenu.svelte`, `KeybindingsHelp.svelte`, `ProcessPicker.svelte`, `DropZone.svelte`, `NotificationToast.svelte`, `ViewerOverlay.svelte`, `viewers/TreeViewer.svelte`, `viewers/TreeNode.svelte`.

### Task 11: Git widgets
Files: `widgets/GitDiffViewer.svelte`, `widgets/GitStatusWidget.svelte`, `widgets/GitStagingPanel.svelte`, `widgets/GitCommitForm.svelte`, `widgets/GitConflictWidget.svelte`, `widgets/GitDagWidget.svelte`, `widgets/GitBlameWidget.svelte`, `widgets/GitBisectWidget.svelte`. (Alpha diff tints: `#2ea04380`→`diff-added-bg`, `#f8514980`→`diff-removed-bg`.)

### Task 12: Data/grid & status widgets
Files: `widgets/DbResultGridWidget.svelte`, `widgets/CodeGridWidget.svelte`, `widgets/FileGridWidget.svelte`, `widgets/ProcessGridWidget.svelte`, `widgets/ServiceGridWidget.svelte`, `widgets/NetworkGridWidget.svelte`, `widgets/ApiResponseWidget.svelte`, `widgets/BuildResultWidget.svelte`, `widgets/CompilationErrorWidget.svelte`, `widgets/TestResultWidget.svelte`, `widgets/ServiceStatusWidget.svelte`, `widgets/ServerReadyWidget.svelte`, `widgets/ProgressWidget.svelte`, `widgets/TransferProgressWidget.svelte`, `widgets/StdinPromptWidget.svelte`, `widgets/PluginWidgetWrapper.svelte`, `widgets/WidgetRenderer.svelte`, `ObjectTable.svelte`.

### Task 13: Remaining components (chat, desktop, misc)
Files: `AiChat.svelte`, `ClaudeChat.svelte`, `CopilotChat.svelte`, `BackgroundChatIndicators.svelte`, `BackgroundJobList.svelte`, `BackgroundNotifications.svelte`, `BackgroundProcessList.svelte`, `BackgroundPtyList.svelte`, `DesktopOverview.svelte`, `DesktopCard.svelte`, `ProcessPicker.svelte`, `IframeView.svelte`, `ErrorBoundary.svelte`, `ErrorFallback.svelte`, `StoreDebug.svelte`, and any file still surfaced by a final `git grep -n -E "#[0-9a-fA-F]{3,8}|rgba\(" src/BeagleTerm.Frontend/src/lib src/BeagleTerm.Frontend/src/App.svelte`. End state: that grep returns nothing in `src/` except the theme definition files (`themes/*.ts`, `global.css` fallback) and any documented exception.

---

## Task 14: E2E light/dark test

**Files:**
- Create: `tests/playwright/tests/theme.spec.ts`

- [ ] **Step 1: Write the test**

```ts
// tests/playwright/tests/theme.spec.ts
import { test, expect } from '@playwright/test';

async function surfaceBase(page) {
  return page.evaluate(() =>
    getComputedStyle(document.documentElement).getPropertyValue('--surface-base').trim()
  );
}

test.describe('theme follows prefers-color-scheme', () => {
  test('dark scheme applies dark surface', async ({ page }) => {
    await page.emulateMedia({ colorScheme: 'dark' });
    await page.goto('/');
    await expect.poll(() => surfaceBase(page)).toBe('#1e1e1e');
    expect(await page.evaluate(() => document.documentElement.dataset.appearance)).toBe('dark');
  });

  test('light scheme applies light surface', async ({ page }) => {
    await page.emulateMedia({ colorScheme: 'light' });
    await page.goto('/');
    await expect.poll(() => surfaceBase(page)).toBe('#ffffff');
    expect(await page.evaluate(() => document.documentElement.dataset.appearance)).toBe('light');
  });

  test('live OS change re-themes without reload', async ({ page }) => {
    await page.emulateMedia({ colorScheme: 'dark' });
    await page.goto('/');
    await expect.poll(() => surfaceBase(page)).toBe('#1e1e1e');
    await page.emulateMedia({ colorScheme: 'light' });
    await expect.poll(() => surfaceBase(page)).toBe('#ffffff');
  });
});
```

- [ ] **Step 2: Run it** (backend + frontend must be running per CLAUDE.md E2E setup)

Run: `cd tests/playwright && npx playwright test tests/theme.spec.ts`
Expected: 3 passed. If the live-change test fails, the matchMedia listener in `theme.svelte.ts` is not wired to both queries — fix the store, not the test.

- [ ] **Step 3: Commit**

```bash
git add tests/playwright/tests/theme.spec.ts
git commit -m "test(theme): e2e light/dark via emulateMedia + live OS change"
```

---

## Task 15: Verify WebView2 honors prefers-color-scheme (production host)

**Files:** (investigation; possible edit to Photino host config)
- Inspect: `src/BeagleTerm/` for the Photino window setup / WebView2 environment options.

- [ ] **Step 1: Locate the WebView2/Photino host configuration**

Run: `git grep -n -iE "PreferredColorScheme|CoreWebView2|PhotinoWindow|WebView2" src/BeagleTerm`
Read the window-construction code.

- [ ] **Step 2: Confirm `PreferredColorScheme` is `Auto` (or unset → defaults to Auto)**

If the host pins `CoreWebView2.Profile.PreferredColorScheme` to a fixed value, change it to `CoreWebView2PreferredColorScheme.Auto` so the WebView follows the OS. If Photino does not expose it, document that the WebView2 default (`Auto`) applies. No code change is needed if it is already Auto/unset.

- [ ] **Step 3: Manual verification in the real app**

Build & run the desktop app (per CLAUDE.md backend run command). Toggle the OS theme (Windows Settings → Colors → Light/Dark) and confirm the running app re-themes live. If it does NOT, the OS-driven mechanism is unavailable in WebView2 — fall back: call `themeStore.setTheme()` from a minimal default and surface a follow-up note (the store already exposes the hook; no UI is built in this effort).

- [ ] **Step 4: Commit (only if host config changed)**

```bash
git add src/BeagleTerm/<host-file>
git commit -m "fix(theme): ensure WebView2 PreferredColorScheme follows OS (Auto)"
```

---

## Task 16: Documentation

**Files:**
- Modify: `CLAUDE.md`

- [ ] **Step 1: Add a "Theming" subsection** under Architecture describing: intent slots in `src/lib/theme/slots.ts`, one definition file per theme in `themes/`, `theme.svelte.ts` applies tokens to `:root` + xterm + CodeMirror, OS-driven via `prefers-color-scheme` (default dark), and the rule: **new UI must use `var(--<slot>)`, never hardcoded hex**; add a slot if no intent fits.

- [ ] **Step 2: Commit**

```bash
git add CLAUDE.md
git commit -m "docs: document the intent-based theme system"
```

---

## Self-Review Notes (addressed in this plan)

- **Spec coverage:** intent slots (T1), definition files (T2–T3), runtime switch + OS detection (T5–T6), terminal registry + two-site unification (T7), CodeMirror (T8), full 586-color migration (T9–T13), slot-completeness test (T4), E2E (T14), WebView2 gate (T15), docs (T16). All spec sections mapped.
- **Type consistency:** `themeStore` API (`current`, `init`, `setTheme`, `getXtermTheme`, `registerTerminal`, `onChange`) defined once in T5 and consumed verbatim in T6–T8. `tokensToXterm`/`editorThemeFor`/`detectAppearance` are the exact names used downstream. `TokenMap`/`ThemeSlot`/`Theme`/`Appearance` defined in T1–T2, reused throughout.
- **No dangling var():** T6 Step 1 note adds `--ansi-magenta` to the fallback so the `--accent-purple` alias resolves pre-mount.
- **Green between tasks:** T2 includes a `light.ts` stub so the registry import compiles before T3 fills real values.
- **Rules honored:** cleanup-on-destroy (T7 unregister in dispose, T8 `unsubTheme?.()`); uniform-pty-behavior (T7 single creation path); single-source-of-truth (one token map drives DOM + xterm + CodeMirror).
