# Surfaces: programs show things beside their terminal, and the user answers

A **surface** is something a program in a BeagleTerm terminal asks the window to draw next to it:
a pinned progress note, a plan to approve, a table, a chart, a form, a list, a progress bar, or a
full HTML page. Surfaces can carry **actions**. When the user presses one, the program hears about
it, so an agent can ask a question and wait for the answer without typing into anyone's prompt.

Design: `docs/plans/2026-11-15-pluggable-surfaces.md`. Agent instructions:
`tools/beaglectl/agent-plugin/beagleterm/skills/beagleterm-surfaces/SKILL.md`.

## Where it lives

The daemon is the source of truth, as it is for mailboxes. Surfaces are kept **in memory**, so they
survive GUI reloads and reconnects but not a daemon restart.

| Piece | File |
|---|---|
| Store: bounds, rate limit, event queue, waiters | `src/BeagleTerm.SessionServer/Surfaces/SurfaceStore.cs` |
| `surface.*` RPCs and the subscriber broadcast | `src/BeagleTerm.SessionServer/Surfaces/SurfaceRpcHandler.cs` |
| Owner exit hook | `ProcessRpcHandler.ProcessGone` → `SurfaceRpcHandler.OnProcessGone` |
| GUI relay (`surface:list`, `surface:action`, `surface:dismiss`) | `src/BeagleTerm/App/Handlers/SurfaceMessageHandler.cs` |
| Broadcast forwarding (`surface.changed` / `surface.removed`) | `src/BeagleTerm/App/Handlers/SmHandler.cs` (router map) |
| Frontend mirror | `src/BeagleTerm.Frontend/src/lib/stores/surfaces.svelte.ts` |
| Drawing | `src/BeagleTerm.Frontend/src/lib/components/surfaces/` (`SurfaceStrip`, `SurfaceCard`, `SurfaceChart`, `SurfaceFrame`) |
| Chart geometry | `src/BeagleTerm.Frontend/src/lib/utils/surface-chart.ts` |
| Strict markdown | `renderSurfaceMarkdown` in `src/BeagleTerm.Frontend/src/lib/utils/markdown.ts` |
| MCP tools | `tools/beaglectl/surface_mcp.go` |

## The record

    {id, ownerProcessId, emitter{processId,name,paneId}, carrier, kind, title, placement,
     data, actions[{id,label,key,style,effect{type,target,command}}], state, seq, updatedAt}

- `id` is the emitter's own (1–64 of `A-Za-z0-9-_.:`). Posting the same id again replaces the
  surface, and its `seq` increases. The frontend never lets a frame with a lower `seq` overwrite one
  with a higher `seq`.
- The **owner** is the daemon process the poster runs in. It is resolved by the daemon from `as`
  (BEAGLE_PROCESS_ID, `%N`) and never taken from the caller. `emitter` is filled in from the same
  resolution.
- `kind` is fixed once posted. A different kind needs a new id.
- `placement`: `panel` (the default), `pinned`, `overlay`, `inline`. The strip above a terminal's
  output draws `pinned` (collapsed to a line) and `panel`. Overlay and inline placements are not
  drawn yet.
- `state`: `fresh`, `stale` (the emitter is recomputing), `closed` (the owner exited; see below).

| kind | required data | notes |
|---|---|---|
| markdown | `markdown` | raw HTML shows as text; no image loads; no heading ids |
| table | `rows[]` | `columns[{key,label}]` optional (else the first row's keys); 500 rows drawn |
| chart | `series[{name, points}]` | `type` line, area or bar; string x values are categories; 12 series × 2000 points |
| form | `fields[{name, …}]` | text, textarea, select, checkbox, number; the values ride an event action |
| list | `items[]` | `{id, label, detail?, badge?}` |
| progress | — | `{value, max?, label?}` |
| frame | `html` | a full page in a sandbox; see below |

## Carriers

| Carrier | Who | Status |
|---|---|---|
| `mcp` | `beaglectl mcp` tools (`surface_post`, `surface_update`, `surface_close`, `note_pin`, `surface_ask`, `surface_wait_event`) | done |
| `rpc` | anything speaking JSON-RPC to the daemon (`surface.post {as, carrier:"rpc", …}`) | done |
| `socket` | the terminal socket (`BEAGLE_TERMINAL_SOCKET`) | not yet: daemon-hosted terminals have no socket yet |
| `osc` | `OSC 1337;BeagleSurface=` | not yet. A frame is refused from it even then. |

## Actions and what a press does

| effect | Carried out by | What happens |
|---|---|---|
| `event` (default) | daemon | queued for the owner; `surface.waitEvent` / `surface_wait_event` / `surface_ask` returns it |
| `open` | GUI | an `http(s)` target opens through the app's page opener, with the host's localhost port forwarded |
| `command` | GUI | the exact line is shown, and on agreement it is typed into the owner's terminal **without Enter** |

`surface.action` refuses a non-event action, because the daemon never runs anything. A frame may raise
an action id it never declared, so a page can define its own buttons. When the user dismisses a
surface, the owner receives a `dismissed` event.

## Frames

`SurfaceFrame.svelte` writes the page into an `<iframe sandbox="allow-scripts" srcdoc>`, which gives it
an opaque origin. The page cannot use same-origin APIs, forms, popups or top navigation. The
document begins with its own Content-Security-Policy, **before** any of the program's markup:

    default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: blob:;
    font-src data:; media-src data: blob:; connect-src 'none'; frame-src 'none'; form-action 'none'; base-uri 'none'

A policy that appears later in the page can only narrow this one. The page reaches the app through
`window.beagle` only:

- `action(id, values)` raises an event.
- `onData(fn)` and `data` deliver every `data` field except `html`, pushed again on each update.

The window accepts a message only if `event.source` is that frame's own window, and only in two
shapes (`readFrameMessage`). Actions are rate-limited to a burst of 5, then 2 a second, and
`values` are bounded as the daemon bounds them. A new `html` reloads the page. Any other change is
pushed to it.

## Bounds (refused, never silently dropped)

| Limit | Value | Refusal reason |
|---|---|---|
| Payload | 64 KiB (frame 512 KiB) | `too-large` |
| Surfaces per owner | 32 | `too-many` |
| Store total | 8 MiB | `store-full` |
| Posts per owner | 5/s, burst 20 | `rate-limited` |
| Actions per surface | 16 | `bad-actions` |
| Queued events per owner | 64 | `queue-full` |
| Event values | 16 KiB | `too-large` |
| `waitMs` | 600 000 | — |
| Command effect | one line, ≤ 1024 chars | `bad-actions` |

Every refusal is an `InvalidParams` reply with `{reason}`. The GUI relay passes the reason on as
`code`. A daemon from before surfaces answers `-32601`, which the relay reports as `unsupported`; the
frontend treats that host as having no surfaces.

## Lifetime

- When the owner exits, its unpinned surfaces are removed (`surface.removed {reason:"owner-exited"}`).
  Pinned ones stay as `state:"closed"` with no actions until the user dismisses them. Queued events
  are dropped and any waiter is woken.
- GUIs subscribe per host with `surface.list {subscribe:true}` on every `sm:connected`. A client's
  subscription ends with its connection. On reconnect the GUI re-lists rather than trusting what it held.

## Not done yet

- OSC and terminal-socket carriers, including the socket's token and `beagle-terminal.kdl` entries.
- Overlay and inline placements, and moving a surface between placements.
- A `surface` keymap context (action `key`s are shown in tooltips but not bound).
- Surfaces in agent chats (`/claude`): the strip is drawn for terminals only.
- E2E on WSL and SSH. A local daemon + `beaglectl mcp` round trip (post, pin, refuse, ask → press →
  answer) has been run by hand. The frontend is covered by unit tests only.
