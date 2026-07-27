# Theme Color Migration Map (authoritative)

Mechanical migration of hardcoded colors in `src/BeagleTerm.Frontend/src/**/*.svelte`
to `var(--<slot>)`. Use THIS table verbatim. Do not invent slots or values.

## Hard rules

1. **Only edit `.svelte` files in your assigned batch.** Never edit theme
   definition files (`src/lib/theme/**`, `src/styles/global.css`).
2. **Never touch dynamic/computed colors.** Leave any color built from a JS
   expression untouched, e.g. `` `rgb(${gray},${gray},${gray})` ``,
   `` `rgb(${r&255},${g&255},${b&255})` ``, `hsl(${...})`, or any hex/rgb inside
   a template literal with `${}`. These encode data (heatmaps, DAG node hues),
   not theme. (Primarily in `git-blame.ts` and `OutputBlock.svelte` — out of scope.)
3. **Bare literals → `var(--slot)`.** Replace a direct literal value:
   `color: #ef4444;` → `color: var(--intent-error);`.
4. **`var(--legacy, #hex)` fallbacks → simplify to the intent slot.**
   `border: 1px solid var(--border-color, #3c3c3c);`
   → `border: 1px solid var(--border);` (the legacy var is already aliased to the
   slot; drop the dead fallback). If unsure of the slot, keep `var(--legacy)`
   without the hex fallback.
5. **xterm `ITheme` object literals** (JS, not CSS) are already handled centrally
   in `pty-setup.ts` — if you find another inline xterm theme, STOP and report it;
   do not migrate it by hand.
6. After editing, the file must still `pnpm check` clean. Report any literal that
   has NO good slot match instead of guessing.

## Mapping table (literal → slot)

### Surfaces / neutrals
| Literal(s) | Slot |
|---|---|
| `#1e1e1e`, `#1e1e2e` | `surface-base` (bg) / `term-bg` (xterm only) |
| `#252526`, `#2d2d2d`, `#2a2a3e` | `surface-raised` |
| `#2d2d30`, `#333`, `#333333` | `surface-overlay` |
| `#3c3c3c`, `#3e3e42`, `#2a2d2e`, `#4a4a4a`, `#5a5a5a` | `surface-hover` (background) / `border` (border/outline) |
| `#37373d` | `surface-selected` |
| `#4e4e52`, `#585b70` | `border-strong` |

### Text
| Literal(s) | Slot |
|---|---|
| `#d4d4d4`, `#cccccc`, `#cdd6f4`, `#e5e5e5`, `#cdd6f4` | `text-primary` |
| `#808080`, `#888`, `#888888`, `#a6adc8` | `text-muted` |
| `#6a6a6a`, `#8595`, `#8593`, `#8681` | `text-subtle` |
| `#ffffff`, `#fff` | `text-on-accent` (on colored bg) / `text-primary` (plain) |
| `#000000`, `#000` | `surface-base` (if bg) / `text-primary` (rare) |

### Status (Tailwind-dominant — these are the bulk)
| Literal(s) | Slot |
|---|---|
| `#ef4444`, `#f44747`, `#f48080`, `#dc2626`, `#ff0000`, `#e06c75`, `#cd3131`, `#5c5cff`(error?) | `intent-error` |
| `#eab308`, `#dcdcaa`, `#f59e0b`, `#ffff00`, `#d7ba7d`, `#e5c07b` | `intent-warning` |
| `#22c55e`, `#10b981`, `#98c379`, `#6a9955`, `#608b4e` | `intent-success` |
| `#3b82f6`, `#569cd6`, `#61afef`, `#00d4ff`, `#0000ee` | `intent-info` (status) / `accent` (chrome: focus ring, selection, link) |
| `#06b6d4`, `#56b6c2`, `#0598bc` | `accent-cyan` |
| `#a855f7`, `#c678dd`, `#c586c0`, `#ff00ff` | `category-accent` |
| `#f97316`, `#ce9178`, `#d19a66` | `obj-process` (orange) |

> Status `-bg` tints: when a literal is a translucent status background
> (e.g. `rgba(220,50,50,0.15)`, `rgba(220,38,38,0.15)`) use the matching
> `--intent-*-bg` slot, or `color-mix(in srgb, var(--intent-error) 15%, transparent)`.

### Diff / git
| Literal(s) | Slot |
|---|---|
| `#2ea043`, `#2ea04380` | `diff-added` / `diff-added-bg` (the `80` alpha → `-bg`) |
| `#f85149`, `#f8514980` | `diff-removed` / `diff-removed-bg` |

### Object types
| Literal(s) | Slot |
|---|---|
| `#4ec9b0` | `obj-file` (file/teal context) / `intent-success` (generic "ok") |
| `#569cd6` | `obj-dir` (dir context) / `accent` (chrome) / `intent-info` (status) |

### Translucent scrims / glows
| Literal(s) | Slot |
|---|---|
| `rgba(0,0,0,0.3..0.7)` (overlay/backdrop) | `scrim-overlay` |
| `rgba(255,255,255,0.0x)` (hover tint) | `surface-hover-scrim` |
| `rgba(255,255,255,0.3..0.7)` (text-ish) | `text-muted` / `text-subtle` (pick by use) |
| `rgba(<accent>,0.3..0.5)` (focus glow) | `focus-glow` |

## Disambiguation by CSS property
- `background` / `background-color` on a neutral → `surface-*`.
- `border` / `border-color` / `outline` on a neutral → `border` (or `border-strong` for emphasized).
- `color` on text → `text-*` for neutrals, `intent-*` for status text.
- Focus ring / `:focus-visible` outline → `focus-ring`.
- Selection background → `term-selection-bg` (or `accent` if not terminal).

When a neutral gray could be `surface-hover` or `border`, the CSS property decides
(background → surface-hover; border/outline → border).
