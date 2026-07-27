# Theme System: Intent-Based Slots with OS-Driven Light/Dark

**Date:** 2026-06-03
**Status:** Approved (design)
**Author:** brainstorming session

## Goal

Add light/dark mode support to the BeagleTerm frontend, driven automatically by
the operating system's `prefers-color-scheme`. Rather than a one-off light
palette, build an **intent-based theme system**: semantic color slots, one
simple definition file per theme, and a runtime that switches between themes.

## Decisions (from brainstorming)

1. **Trigger:** Follow the OS automatically via `prefers-color-scheme`. No
   in-app control in this effort, but the architecture must allow adding a
   manual toggle and additional themes later with minimal change.
2. **Scope:** Full migration. All ~586 hardcoded hex colors across 59
   components move to semantic theme slots so light mode is consistent
   everywhere. Done in reviewable batches.
3. **Single source of truth:** TS theme objects (Option B), not pure CSS files,
   because xterm.js and CodeMirror need JS color values and would otherwise
   duplicate/drift.
4. **Light palette basis:** VS Code Light+ (white/grey surfaces, blue accent).
5. **Dark theme is a refactor, not a redesign:** `dark.ts` is populated with the
   existing palette verbatim — no visual change in dark mode.

## Current State

- `src/styles/global.css` defines a single dark theme as CSS custom properties
  in `:root` (`--bg-primary`, `--fg-primary`, `--accent-*`, etc.).
- ~586 hardcoded hex colors across 59 `.svelte` files do **not** reference those
  variables — they will stay dark under any theme switch until migrated.
- The xterm/PTY terminal theme is a hardcoded JS object (`PTY_THEME` in
  `src/lib/utils/pty-setup.ts`), and `PtyTerminal.svelte` (fullscreen PTY) holds
  a second, byte-identical inline copy via a direct `new Terminal({...})` call.
- CodeMirror (FileEditor) carries its own theme.

## Architecture (Option B)

Each theme is a flat TS object. A small runtime store applies the active
theme's tokens to the DOM as CSS custom properties **and** hands the same token
object to the JS-driven surfaces (xterm, CodeMirror). "Switch themes" = "apply a
different object."

### File layout

```
src/lib/theme/
  slots.ts          # slot-name union + TokenMap type (compile-time safety)
  themes/
    dark.ts         # { id:'dark',  label:'Dark',  appearance:'dark',  tokens:{…} }
    light.ts        # { id:'light', label:'Light', appearance:'light', tokens:{…} }
  registry.ts       # all themes; lookup by id and by appearance
  theme.svelte.ts   # $state store: active theme, OS listener, applyToRoot(),
                    # getXtermTheme(), CodeMirror integration, setTheme()
```

### Slot taxonomy (intent tokens)

Named by purpose, never by color.

- **Surfaces:** `surface-base`, `surface-raised`, `surface-overlay`,
  `surface-hover`, `surface-selected`
- **Text:** `text-primary`, `text-muted`, `text-subtle`, `text-on-accent`
- **Lines:** `border`, `border-strong`, `focus-ring`
- **Brand:** `accent`, `accent-hover`
- **Status intents** (each fg + `-bg` tint): `intent-error`, `intent-warning`,
  `intent-success`, `intent-info`
- **PowerShell streams** alias onto status: stdout=`text-primary`,
  stderr=`intent-error`, warning=`intent-warning`, verbose=`text-muted`,
  debug=`text-subtle`, info=`intent-info`
- **Diff:** `diff-added`, `diff-added-bg`, `diff-removed`, `diff-removed-bg`
- **Git status:** `git-modified`, `git-added`, `git-deleted`, `git-untracked`,
  `git-conflict`
- **Object types:** `obj-file`, `obj-dir`, `obj-process`, `obj-generic`
- **Terminal (xterm):** `term-bg`, `term-fg`, `term-cursor`, `term-selection`,
  and the 16 ANSI slots `ansi-{black,red,green,yellow,blue,magenta,cyan,white}`
  plus their `bright-` variants
- **Translucent intents (alpha-carrying):** some real colors are intentionally
  semi-transparent so the layer beneath shows through — flattening them to
  opaque changes meaning (a 50%-alpha diff tint over a light surface must not
  become a solid block). These slots store full `rgba()` / `#rrggbbaa` values,
  not opaque hex. Confirmed needs: `diff-added-bg` and `diff-removed-bg` are
  alpha tints (`#2ea04380`, `#f8514980` today), plus ~29 `rgba(...)` literals
  across ~15 components for overlay scrims, focus glows, and hover scrims:
  `scrim-overlay` (dialog/backdrop), `focus-glow`, `surface-hover-scrim`.
  Token values are stored as alpha colors per theme; where the alpha is applied
  over a themed base, prefer `color-mix(in srgb, var(--slot) X%, transparent)`
  so the tint tracks the theme. The "every theme defines every slot" test
  applies to these too.

Non-color tokens (`--font-mono`, spacing, radius, scrollbar widths) remain in
`global.css` — they are not theme-dependent.

### Runtime (`theme.svelte.ts`)

- **Init:** probe `matchMedia('(prefers-color-scheme: light)')` — match → light,
  otherwise → dark (default-dark rule, see Edge Cases). Pick theme by
  `appearance`, call `applyToRoot()`.
- **`applyToRoot(theme)`:** for each token,
  `documentElement.style.setProperty('--' + slot, value)`; also set
  `documentElement.dataset.appearance = theme.appearance` for the rare CSS rule
  that a variable can't express (e.g. inverting a shadow).
- **Live OS changes:** the matchMedia listener re-applies without reload.
- **No in-app control** in this effort, but the store exposes `setTheme(id)` so
  a toggle is a future one-liner.
- **xterm:** `getXtermTheme()` derives the `ITheme` from active tokens. On theme
  change, set `term.options.theme` (xterm v6 live-swap API — repaints the
  existing buffer).
  - **Two creation sites — unify first.** There are **two** independent
    `Terminal` creation paths today, each with its own hardcoded palette:
    (1) `createPtyInstance(...)` in `pty-setup.ts` using `PTY_THEME`, held
    component-locally as `let pty` in `InlinePtyTerminal.svelte` (inline PTYs);
    and (2) `PtyTerminal.svelte` which calls `new Terminal({...})` directly with
    its **own inline theme object** — it does NOT go through `createPtyInstance`
    or `PTY_THEME` (fullscreen PTY). If only `PTY_THEME` is replaced, the
    fullscreen `PtyTerminal` stays permanently dark. **Required:** route
    `PtyTerminal` through `createPtyInstance` / a single `getXtermTheme()` source
    so there is ONE terminal palette (also satisfies the `uniform-pty-behavior`
    expectation that inline and fullscreen PTYs behave identically). Delete the
    inline theme object in `PtyTerminal.svelte`.
  - **Prerequisite (not a one-liner):** there is **no central registry of live
    `Terminal` instances**. `pty.svelte.ts` tracks session modes / buffers /
    iframe state but not the `Terminal` objects. This effort must FIRST add a
    terminal registry — register on create (covering BOTH sites above; once
    unified, the single `createPtyInstance` is the natural hook), unregister on
    destroy (per the cleanup-on-destroy discipline) — so the store can iterate
    live terminals to re-theme them. Build this before wiring the swap.
- **CodeMirror:** today `FileEditor.svelte` hardcodes `import { oneDark }` inline
  among its extensions and has no `Compartment`. This effort must (a) author a
  **light** editor theme as an `EditorView.theme` built from the token map (the
  light counterpart does not exist yet), (b) introduce a `Compartment` wrapping
  the active editor theme, and (c) reconfigure that compartment on theme change.
  The dark editor theme can remain `oneDark` (or be rebuilt from tokens for
  consistency — implementer's call), but the light one is new work derived from
  the slots.

`global.css` keeps its `:root` block as **fallback defaults** (the dark values)
so anything rendered before the store mounts still looks correct.

## Migration of the 586 colors

Mechanical, file-by-file: replace each `#hex` with the matching `var(--slot)`.
When a literal has no matching intent, **add a slot** rather than inventing a
one-off color. Batched by area (git widgets, viewers, chrome, dialogs, …) so
each batch is independently reviewable and verifiable. Each batch is checked in
both modes via the agnt proxy / screenshots.

## Error Handling / Edge Cases

- **Missing token:** a theme that omits a slot would yield an empty `var()`.
  Prevented by the `TokenMap` type (compile-time) and a test asserting every
  theme defines every slot (runtime).
- **Pre-mount render:** covered by the `:root` fallback defaults in `global.css`.
- **OS with no preference / default rule (final, as implemented):** the light
  and dark queries cannot distinguish "no preference" from "prefers light" — under
  no-preference, Chromium reports `(prefers-color-scheme: light)` as matching
  (light is the web default). So the conventional **follow-OS** rule is used:
  `matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light'` — OS dark
  → dark, otherwise → light. On real Windows/WebView2 the OS always reports a
  concrete light/dark setting, so the only case resolving to the light default is a
  browser reporting no preference at all (effectively test-only). Both queries are
  listened to for live changes. (Earlier drafts proposed defaulting dark on
  no-preference via a light-query probe; that was dropped because the queries are
  not separable and the case is moot on the target platform.)
- **Photino/WebView2 (must verify before committing to no-toggle):** WebView2
  honors `prefers-color-scheme` only when the host's
  `CoreWebView2.Profile.PreferredColorScheme` is `Auto` (the default, which
  follows the OS). If the Photino host pins it to a fixed value or never sets it,
  the OS-driven trigger — the entire stated mechanism — silently does nothing in
  production while working in the Vite dev browser. **Verification step (gates
  the approach):** confirm the Photino/WebView2 host leaves `PreferredColorScheme`
  at `Auto` (or set it explicitly), and confirm `matchMedia` change events fire
  inside the production WebView2 host. If OS-driven detection cannot be made to
  work in WebView2, fall back to a minimal manual default + `setTheme()` hook
  (already exposed by the store) rather than shipping a no-op.

## Testing

- **Unit/spec:** every registered theme defines every slot in `slots.ts`.
- **Unit:** `getXtermTheme()` maps tokens to a complete `ITheme`.
- **E2E (Playwright):** `emulateMedia({ colorScheme: 'light' | 'dark' })`, load
  key screens, screenshot, and assert the computed value of `--surface-base`
  flips. This surfaces any un-migrated hardcoded color visibly. Include a screen
  with a live PTY terminal and one with the CodeMirror editor open, to prove the
  JS-driven surfaces re-theme.
- **Manual/host check:** verify in the actual Photino/WebView2 build that toggling
  the OS theme re-themes the running app (the WebView2 gate above).

## Out of Scope

- In-app theme toggle / theme picker UI (architecture leaves room; not built).
- Additional themes beyond light + dark (one file each when wanted).
- Redesigning the dark palette.
- User-authored custom themes / import.
