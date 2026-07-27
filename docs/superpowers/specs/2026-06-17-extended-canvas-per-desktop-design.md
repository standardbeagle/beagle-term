# Extended Canvas per Desktop — Design Spec

**Date:** 2026-06-17
**Status:** Approved (brainstorm), pending implementation plan
**Scope:** A tiling, multi-canvas workspace per desktop with backend-owned layout, CLI-scriptable layouts, and an activation-ring / throbber / toast feedback layer.

## 1. Summary

Today each BeagleTerm desktop renders a single command **stream** (an inline scrollback of completed executions) with one foreground process and a sidebar dock of background tasks. This feature turns each desktop into a **tiling canvas**: the stream becomes the default pane, and live/background surfaces (PTYs, jobs, AI chats, viewers, widgets, extra streams) can be tiled beside it, fullscreened, or sent back to the dock. Each desktop gains **left** and **right** offscreen panels — additional tiling canvases you slide to. Layouts are **scriptable from the CLI** and persist on the backend like everything else (tmux architecture). A feedback layer (activation rings, throbbers, click-to-focus toasts) keeps the multi-pane workspace legible.

This design was validated through visual brainstorming. Locked decisions:

- **Spatial model:** the center desktop is a tiling grid; the stream is the default pane and live tasks split in beside it. Left + right offscreen panels are additional tiling canvases.
- **Tiling discipline:** internal **binary split tree** + named **presets** as the ergonomic default surface; low-level split/swap/resize available underneath.
- **Lifecycle:** every surface is in exactly one of **Docked ↔ Tiled ↔ Fullscreen**, and remembers which canvas it lives in.
- **Tileable surfaces:** command stream (always, default pane), PTY/TUI, background processes & jobs, AI chat, viewers, object/data widgets, additional command streams.
- **Navigation:** Alt-layer keymap with **directional (HJKL/arrows) + cyclic** tile focus.
- **CLI scripting:** all three tiers (imperative verbs + named save/load + auto-apply on new desktop) and both formats (canonical JSON tree + hand-authorable verb sequence).
- **Feedback:** activation ring on focused tile *and* focused canvas; throbber state dot in tile header and dock entry; click-to-focus toasts.

## 2. Goals / Non-Goals

### Goals
- Tile any supported surface within a desktop across three canvases (left/center/right).
- Keep the command stream as the persistent default pane; preserve its scrollback.
- Backend-owned, persistent layout that survives GUI restart / reconnect (tmux model).
- Full keyboard control of tiling, focus, panels, and pane state.
- CLI-scriptable, reusable, auto-applied layouts.
- Legible feedback: where am I (rings), what's busy (throbbers), what happened (toasts).

### Non-Goals
- Freeform/floating window dragging with absolute positioning (tiling only).
- Cross-desktop tiling (a canvas belongs to exactly one desktop).
- Multi-monitor / OS-window splitting (single WebView surface).
- Detaching a pane into a separate OS window.
- A separate freeform geometry engine (absolute pixel positions).

**In scope (clarification):** manual mouse-resize of a split divider is supported, but only as a thin wrapper that writes the same `SplitNode.ratio` the keyboard resize uses — not a separate geometry system.

## 3. Core Model (backend-owned)

Per `.claude/rules/tmux-architecture.md`, **all layout state lives on the backend `LayoutService`** (the existing owner of desktop layout, already migrated off the GUI). The frontend renders the backend snapshot and never invents layout.

### 3.1 Entities

```
Desktop
  id, name, createdAt
  canvases: { left: Canvas, center: Canvas, right: Canvas }
  dock: Surface[]                      // state == 'docked', not in any tree
  focusedCanvasId: 'left'|'center'|'right'
  defaultLayoutRef?: string            // startup layout applied on create

Canvas
  id: 'left'|'center'|'right'
  root: TileNode | null                // null == empty canvas
  focusedPaneId?: string

TileNode = SplitNode | PaneNode
SplitNode
  kind: 'split'
  orientation: 'h' | 'v'               // h = side-by-side, v = stacked
  ratio: number                        // 0..1, size of first child
  children: [TileNode, TileNode]       // exactly two

PaneNode (leaf)
  kind: 'pane'
  paneId: string
  surface: SurfaceRef

SurfaceRef
  surfaceId: string
  surfaceKind: 'stream'|'pty'|'bgproc'|'job'|'aichat'|'viewer'|'widget'
  ref: string                          // sessionId / processId / executionId / viewerId / chatId / streamId
  state: 'tiled' | 'full'              // docked surfaces live in Desktop.dock, not a tree
  homeCanvasId: 'left'|'center'|'right'
```

Notes:
- A **binary** tree (exactly two children per split) represents every preset and any nested arrangement. Presets are pure constructor/reshaper functions over this tree.
- The **stream** is a surface like any other; there is at least one stream surface per desktop (the default center pane). Additional streams are allowed (a second interactive shell pane).
- `state: 'full'` means the pane is maximized over its canvas; the tree is preserved underneath and restored on un-zoom. At most one `full` pane per canvas.
- Docked surfaces are removed from the tree and pushed to `Desktop.dock`; re-tiling pops them back into `homeCanvasId`.

### 3.2 Presets

Pure functions `Canvas -> Canvas` (or `(surfaces[]) -> Canvas`):
- `single` — one pane fills the canvas.
- `2-col` / `3-col` — N side-by-side panes (`h` splits).
- `2x2` — grid via nested splits.
- `main+stack` — a large master pane (the stream) with remaining surfaces stacked down one side; knobs: master ratio, stack side.

New surfaces flow into the "next slot" defined by the active preset; when no preset is active (freeform tree edits), new surfaces split the focused pane.

### 3.3 Persistence

`LayoutService` mirrors the extended model to `SessionStore` (SQLite) on every mutation and broadcasts the full snapshot. Today `PersistLocked` writes flat desktop + process rows; the recursive `TileNode` tree, dock list, and per-canvas focus do **not** fit that flat shape. The chosen representation: store the per-desktop canvas/tree/dock/focus structure as a **JSON-blob column** on the desktop row (a new `layout_json` column), leaving the existing flat process rows intact for backward compatibility and for consumers that only need the process list. Round-trips restore canvases, trees, dock, and focus from the blob. Surfaces whose underlying session is dead on restore are pruned (mirrors today's `renderRestoredLayout` dead-PTY filtering); their pane slots collapse and the parent split is replaced by its surviving child.

## 4. Backend Messages

Extend the existing `desktop:*` handler set (in `LayoutHandler.cs` → `LayoutService.cs`) with a `layout:*` family. All mutate the backend tree and trigger a single broadcast.

| Message | Payload | Effect |
|---|---|---|
| `layout:applyPreset` | `{ canvasId, preset, options? }` | Reshape a canvas to a named preset |
| `layout:split` | `{ paneId, orientation, command?, surface? }` | Split a pane; optionally launch a command/surface into the new leaf |
| `layout:moveTile` | `{ paneId, target }` (`left|center|right|dock`) | Re-home a pane to another canvas or dock it |
| `layout:setPaneState` | `{ paneId, state }` (`tiled|full|docked|restore`) | Change lifecycle state |
| `layout:focusPane` | `{ canvasId, paneId? , direction?, cycle? }` | Set focused pane (directional or cyclic) |
| `layout:focusCanvas` | `{ desktopId, canvasId }` | Set focused canvas (slides panel in) |
| `layout:resizePane` | `{ paneId, direction, delta }` | Adjust nearest split ratio |
| `layout:save` | `{ name, scope? }` | Persist current desktop layout under a name |
| `layout:load` | `{ name, canvasId? }` | Apply a saved layout |
| `layout:apply` | `{ script }` (JSON tree or verb list) | Apply a layout script |
| `layout:export` | `{ desktopId, format }` | Return a re-runnable script (JSON or verbs) |
| `layout:setDefault` | `{ name, scope }` (`desktop|global`) | Set startup layout applied on new-desktop create |

The extended **`LayoutSnapshot`** carries, per desktop: the three canvases (each with its tile tree + focused pane), the dock list, and `focusedCanvasId`. `DesktopSnapshot` / `ProcessSnapshot` are extended (not replaced) so existing consumers keep working during migration.

**Remote resources:** for remote desktops (WSL/SSH/workspace), `/layout` operations and surface creation run on the **remote** host via the session bridge, consistent with the tmux rule (`/claude` on a WSL workspace runs on WSL, etc.). Layout structure itself is bridged through the same `LayoutService` snapshot mechanism.

## 5. Frontend (thin renderer)

### 5.1 Components
- `CanvasStage.svelte` — hosts the three canvases for the active desktop; slides the focused offscreen panel into view; center always present.
- `Canvas.svelte` — recursively renders a `TileNode` tree: `SplitNode` → two children with a draggable divider at `ratio`; `PaneNode` → `TileFrame`.
- `TileFrame.svelte` — pane chrome: header (title, throbber, controls), activation ring when focused, hosts the surface body.
- `PaneHost` — maps `surfaceKind` to the existing renderer: stream → the current `Terminal`/execution-list, `pty` → `InlinePtyTerminal`, `viewer` → viewer components, `aichat` → AI chat view, `widget`/`bgproc`/`job` → existing widgets/lists.
- `Throbber.svelte` — state dot (`running|connecting|input|done`).
- Dock — reuse/extend `BackgroundSidebar` + the background list components for `state==docked` surfaces.

### 5.2 Surface preservation
Reuse the existing `InlinePtyTerminal` `onHide`/`onShow` lifecycle and `ExecutionRenderState` so **PTYs (and other live surfaces) are not unmounted** when re-tiled, moved between canvases, fullscreened/restored, or when switching panels/desktops. This is the same mechanism that already keeps PTYs alive across desktop switches; tiling must route through it rather than remounting.

### 5.3 Store
`desktopStore` gains `canvases`, per-canvas trees, `dock`, `focusedCanvasId`, `focusedPaneId`, all derived from the backend `desktop:layout` snapshot. Mutations are sent as `layout:*` commands; the store optimistically reflects them but treats the broadcast as source of truth (existing pattern). The existing `executionsForDesktop(desktopId)` access path is generalized to resolve a stream surface's executions by its pane/surface id.

## 6. Keybindings

All new tiling bindings are added to the existing **`global`** context in `KEYMAP` (`keybindings.svelte.ts`) and dispatched from the same window-level handler as today. No new keybinding *context* is introduced: this codebase distinguishes only `global` (window-level, always active) and `tree` (local to a focused ObjectTable, which already wins via local matching). Tiling is window-level, so it belongs in `global`. There is therefore **no context-precedence ambiguity** — every tiling key is a plain `global` binding. Tiling actions whose target doesn't exist (no focused pane/canvas, or only one pane) are **no-ops handled in the action dispatcher**, not gated by context.

Tiling occupies the **Alt** layer. The table below was reconciled against the current `GLOBAL_BINDINGS` to avoid collisions; the two existing conflicts are resolved as noted.

| Action | Key | Conflict check |
|---|---|---|
| Focus left / right canvas | `Ctrl+Alt+←` / `Ctrl+Alt+→` | free (only `Ctrl+Alt+P`, `Ctrl+Alt+K` were bound) |
| Focus center canvas | `Ctrl+Alt+↓` | free — center is "home stage"; ↓ = return down to center from a side panel (rationale documented in code) |
| Move tile focus (directional) | `Alt+H/J/K/L` or `Alt+←↓↑→` | free (no plain-Alt bindings existed) |
| Cycle tile focus next / prev | `Alt+]` / `Alt+[` | free |
| Split focused pane V / H | `Alt+\` / `Alt+-` | free |
| Close focused pane | `Alt+W` | free (`Ctrl+W` = desktop close; distinct) |
| Send focused tile to left / right panel | `Shift+Alt+H` / `Shift+Alt+L` | free — **replaces** the spec's earlier `Shift+Alt+←/→`, which are bound to `process:cycle-prev/next` |
| Send focused tile to dock | `Shift+Alt+D` | free |
| Zoom / fullscreen toggle | `Alt+Enter` | free |
| Dock / undock focused tile | `Alt+D` | free |
| Cycle preset | `Alt+P` | free — **replaces** `Alt+Space`, which Windows reserves for the system menu |
| Resize focused pane | `Ctrl+Alt+H/J/K/L` | requires freeing `Ctrl+Alt+K` (see below) |

**Required existing-binding change:** `desktop:kill-all` moves from `Ctrl+Alt+K` to **`Ctrl+Alt+Shift+K`** (keeps the K mnemonic, frees `Ctrl+Alt+K` so resize can use the `Ctrl+Alt+HJKL` set symmetric with the `Alt+HJKL` focus set). This is the only change to an existing binding.

Each binding dispatches the corresponding `layout:*` message. Directional **and** cyclic focus are both provided.

**Implementation notes:**
- Add a code comment at the relocated `desktop:kill-all` binding explaining it was deliberately moved off `Ctrl+Alt+K` (reserved for resize) so a future editor doesn't "tidy" it back.
- `Alt+-` and `Alt+\` can be awkward on non-US keyboard layouts (dead keys / AltGr). E2E should verify the tiling keys on at least one non-US layout; provide remappability as part of the (future) keybinding-customization UI.

## 7. CLI Scripting

Slash commands parsed in `Terminal.svelte`, dispatched as `layout:*` messages (running against remote resources for remote desktops):

**Imperative**
- `/layout <preset>` — apply a preset to the focused canvas
- `/split v|h [command]` — split focused pane; optional command launches into the new pane
- `/focus <left|right|up|down|next|prev>`
- `/panel <left|center|right>`
- `/tile <left|right|center|dock|full|restore>` — re-home / change state of focused pane
- `/resize <dir> [n]`

**Saved / reusable**
- `/layout save <name>` · `/layout load <name>`
- `/layout export [--json|--verbs]` — print a re-runnable script
- `/layout apply <name|file>` — run a layout script

**Auto-apply**
- `/layout default <name> [--global|--desktop]` — startup layout applied when a new desktop is created.

**Formats:** saved layouts store the **canonical JSON tree** (what the backend persists). The CLI *also* accepts a **verb-sequence** script (a list of the imperative verbs above) for hand-authoring; `layout:apply` detects and runs either. `layout:export` can emit either form.

Unknown/invalid layout commands surface a warning toast (reusing the existing `slash:unknown` path).

## 8. Visual Feedback

### 8.1 Activation rings
- Focused **tile**: amber ring. Focused **canvas**: subtler blue ring (so you know which canvas arrow keys act on).
- New theme slots `intent-focus` and `intent-focus-canvas` added to `slots.ts`, both theme files (`dark.ts`, `light.ts`), and the `global.css` fallback. No hardcoded hex (per the theming rule; a completeness test asserts every slot is defined).

### 8.2 Throbbers
- A small state dot in each tile header **and** its dock entry: `running` (spin), `connecting` (pulse), `input` (blink — needs input), `done` (solid). Busy dock items get a soft pulsing ring.
- State derives from existing signals: session `connectionStatus`, execution running state, AI input-required, process exit.

### 8.3 Toasts
- Extend the existing `NotificationStore` / `NotificationToast`. Async/layout events (job done, session ready, pane backgrounded) raise a **click-to-focus** toast: clicking focuses the originating canvas + pane (sends `layout:focusCanvas` + `layout:focusPane`). Reuses the existing toast payload-action mechanism (`serverReady` pattern).

## 9. Testing

### Unit (`tests/BeagleTerm.Tests/`)
- Tree operations: split, move, dock/undock, resize ratio math, fullscreen/restore, focus (directional + cyclic) on representative trees.
- Preset functions: each preset produces the expected tree for N surfaces; new-surface slot placement.
- `LayoutService`: mutation → snapshot shape; persistence round-trip (save → restore) including dock and focus; dead-surface pruning on restore.
- Layout script: JSON-tree apply and verb-sequence apply produce identical trees; export round-trips.

### E2E (`tests/playwright/`)
- Tile a PTY beside the stream; verify both render and the PTY is not remounted (stable xterm content) across tiling, canvas switch, and desktop switch.
- Canvas/panel switching via keys slides left/right panels in.
- Keybindings: split, focus (directional + cyclic), move-to-panel, zoom, dock, preset cycle, resize.
- `/layout` scripting: apply preset, save/load, apply a verb script, default-on-new-desktop.
- Feedback: activation ring present on focused tile and canvas; throbber state on a running pane and its dock entry; click-to-focus toast jumps to the source pane.

## 10. Staging / Migration

The model is additive on top of the existing `LayoutService`/`DesktopSnapshot`, so it can land incrementally:

1. **Tree model + LayoutService extension + snapshot** (backend), behind the existing layout broadcast; default layout = `single` stream (current behavior preserved).
2. **CanvasStage / Canvas / TileFrame rendering** + PTY-preserving pane host; stream and PTY surfaces first.
3. **Keybindings + slash commands** for tiling and panels.
4. **CLI save/load/apply/default**; feedback layer (rings/throbbers/toasts).
5. **Remaining surface kinds** — viewers, widgets, jobs, then **AI chat**. AI-chat surfaces are still partly GUI-side (blocked on `LocalSessionBridge` per project memory), so backend ownership of AI-chat panes lands last; until then an AI-chat pane is rendered from GUI state but placed by the backend tree.

Each phase keeps the app shippable: with no tiling actions taken, a desktop is a single-pane stream identical to today.

## 11. Open Risks

- **Surface ↔ process unification:** today `LayoutService` tracks `DesktopProcess`; surfaces are a superset (viewers/widgets/streams aren't processes). The model introduces a `Surface` abstraction the backend must own; PTY/process surfaces map to existing entries, non-process surfaces are new. This is the main backend refactor.
- **PTY remount avoidance** is load-bearing for UX and must be verified by E2E, not assumed.
- **Backend restart between large E2E runs** (known PS runspace exhaustion) applies to the expanded E2E suite.
