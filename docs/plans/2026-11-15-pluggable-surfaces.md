# Plan: pluggable surfaces — BeagleTerm as the UI layer for agents and dev tools

Date: 2026-11-15
Basis: three source reads on 2026-11-15 (frontend surfaces, backend/daemon plumbing, herdr and
comparable tools), agnt's docs and IPC verb list on buildhost1 (`~/work/core/agnt`, docs only — no
implementation was read), and `docs/api/plugin-api.md`, `sdk/protocol/beagle-terminal.kdl`,
`docs/plans/2026-11-03-docked-app-surface.md`, `docs/plans/2026-11-07-competitive-gaps.md`.

This is a plan, not a record of shipped work. Nothing here is built. Items marked **audit** are
claims about existing code that came from a subagent's read and were not re-verified.

## Goal

Any program — agnt, lci, a coding agent, a third-party CLI — can ask BeagleTerm to show something
richer than text, interact with it by keyboard, update it in the background, and keep it visible
while the transcript scrolls. First-party features (git panels, the database browser) use the same
contract as everyone else, so the public protocol is exercised by our own code.

Concretely, from the request of 2026-11-15:

- Pull an agent's subagents out into related panels.
- See the output of related processes (lint, build, dev server).
- SQL access as a panel.
- Remote development that behaves like local.
- A running or responding thing is never lost to the scroll.
- Claude Code can post a summary in the middle of a long task and it stays put.
- Git (and other dev tools) get keyboard-driven panels with responsive background refresh.
- Agents can read the PowerShell help system for commands they have not seen.
- Everything herdr and tmux do, then further, because the renderer is a web page.
- Tight browser integration, with the APIs agnt needs.

## Decisions already made

- **One public protocol, no privileged clients.** agnt does not get its own capability or a private
  seam. It is a client of the surface protocol like lci, Claude Code and third parties. (An earlier
  draft of this discussion proposed an `agnt` capability in the capability plane; that is withdrawn.)
- **agnt owns the dev stack.** Scripts, proxies, tunnels, incidents and page instrumentation stay in
  agnt. BeagleTerm does not build a second task registry with dependency ordering, autostart and
  orphan cleanup. BeagleTerm shows what agnt reports and tracks plain processes itself.
- **Escape sequences carry data and declared actions only.** Custom code (an iframe) requires the
  socket or an installed plugin.
- **First slice is the pinned summary**, end to end. Second is the git keyboard panel.

## What exists (do not rebuild)

| Piece | Where | State |
|---|---|---|
| In-band signals, daemon-parsed | `SessionServer/OscSignals.cs`: OSC 9, 9;4, 99, 777, 7501, 1337 `BeagleState`/`BeagleStatus` | Shipped |
| Socket protocol for a program in a session | `sdk/protocol/beagle-terminal.kdl`: `auth`, `session.info`, `iframe.request/release/postMessage`, `background.start`, `event.publish/subscribe` | Defined; SDKs in c, dotnet, go, java, python, typescript. **Audit** how much is exercised |
| Plugin widgets | `docs/api/plugin-api.md`, `lib/stores/plugins.svelte.ts`, `WidgetRenderer` plugin path | In-app Svelte components with a namespaced `PluginAPI`; messages route to the active PowerShell session |
| Agent-facing control | `tools/beaglectl` (`mcp` on stdio): `terminal_*`, `run_command`, `operation_*`, `browser_*`, `powershell_exec/var`, `widget_get`, `gui_status` | Shipped; `browser_*` and GUI verbs go through the GUI-bound control socket |
| Built-in widgets | `WidgetRenderer.svelte`: ~15 data-only kinds, 5 git kinds bound to a `GitClient` | Shipped |
| Widget panels | `widget-panels.svelte.ts`, `WidgetPanel.svelte` | Git-shaped: `target` is a `GitTarget`, `client` a `GitClient`; only three kinds persist |
| Browser panel | `/browser <url>`, `BrowserProxy` (loopback per-origin proxy, injects `bridge.js`), `browser:command` verbs | Shipped |
| Dock, activity, attention | `DockCard`, `process.activity`, `attentionStore`, goto overlay, `Ctrl+Alt+J` | Shipped |
| Parent link | `BEAGLE_REPORT_TO` / `op start --report-to` types one line into the parent | Shipped; the only process-to-process relation |
| Task worktrees | `/task`, `TaskWorktreeRegistry` | Shipped |
| Database | `db.connect/query/schema/close` on the session's host; SQLite, read-only; overlay only | Shipped |
| Port forwarding | SSH only, GUI-owned, dies with the GUI; WSL relies on localhost mirroring | Shipped |

What does not exist anywhere (**audit**, from the reads): a subagent model for any of the three
agent surfaces (Claude's `parent_tool_use_id` is not read, Copilot drops unmapped SDK events, ACP
`update` is forwarded raw); any record of shells an agent launches (ACP advertises only `fs`, not
`terminal/*`; `ToolCallContent.terminalId` is declared and unread); a pinned or sticky running
block; a general pane tree (one two-process split); pop-out windows; moving a process between
desktops; a prefix key or command palette; an event subscription for outside clients; a token on
the GUI WebSocket (loopback Origin check only).

## The model

### 1. Lineage: what started what

Every running thing is a node with a parent, a role and an owner desktop process:

```
desktop process
└─ agent chat (claude | copilot | acp)
   ├─ subagent
   │  └─ shell it ran
   ├─ background shell (build, lint)
   └─ dev server (agnt script) ── proxy ── browser page
```

The daemon owns the tree (it must survive a GUI restart and hold on remote hosts). `ProcessModel`
gains `parentId` and `role`; `process.spawn` accepts `BEAGLE_PARENT_ID` the way it accepts other
`BEAGLE_*` env today, so a tool that starts a process under a BeagleTerm terminal inherits the
link without knowing about it. `--report-to` becomes a behaviour attached to a lineage edge rather
than the only edge.

Nodes that are not processes — a subagent inside an agent's stream, an agnt script, a proxy — are
registered by whoever knows about them, through the same surface protocol (a surface has an owner;
an owner is a node).

### 2. Surface: the one thing a program can ask for

```
surface {
  id          string   emitter-chosen, stable; a post with a known id replaces in place
  owner       node id  defaults to the emitting process
  kind        string   built-in kind, or "frame"
  title       string
  placement   inline | pinned | panel | overlay
  data        any      shape defined by kind; bounded
  actions     [ { id, label, key?, effect } ]
  state       fresh | stale | closed
}
```

The daemon stores surfaces beside the process that owns them and broadcasts changes; the GUI
renders. A surface's lifetime follows its owner unless it is pinned by the user, in which case it
outlives the owner as a closed, read-only surface until dismissed. What persists across a daemon
restart is the surface record for `pinned` and `panel` placements (kind `surface` in
`desktop_attachments`, following the widget-panel rule: persist the binding, and persist contents
only for kinds that cannot re-derive them — a posted summary cannot, a git status can).

### 3. Three carriers, one result

| Carrier | For | Limits |
|---|---|---|
| `OSC 1337 ; BeagleSurface=<base64 json> ST` | Any program in a PTY, any transport, nothing installed | Tiers 1 and 2 only; size-capped; rate-limited per process like the existing signals; no events back except a declared `effect` |
| Socket (`beagle-terminal` protocol): `surface.post / update / close / subscribe` | Long-lived tools (agnt, lci) that want action events and can stream updates | Authenticated by the session key, as today |
| MCP (`beaglectl mcp`): `surface_post`, `surface_update`, `surface_close`, `note_pin` | Coding agents. `/claude` runs over pipes, so this is its only route | Goes to the daemon directly, not the GUI control socket |

All three land in one daemon handler. The OSC path reuses the parser in `OscSignals.cs`.

### 4. Three rendering tiers

1. **Built-in data kinds.** `markdown`, `table`, `diff`, `tree`, `progress`, `form`, `chart`,
   `list`, plus the existing plain widgets. Data only, themed, safe from any emitter.
2. **Declared actions** on tier 1: buttons and key bindings. An action's `effect` is one of
   `event` (delivered to the emitter over the socket), `open` (a file, URL or another surface) or
   `command` (a command line proposed to the owning session).
3. **`frame`.** A sandboxed iframe with a scoped `PluginAPI` over `postMessage`. Socket or installed
   plugin only. This is the single path for third-party code. In-app Svelte plugins remain for
   trusted installs.

### 5. Four placements

- `inline` — in the execution block or chat message that emitted it.
- `pinned` — in a strip at the top of the owning pane; never scrolls away.
- `panel` — beside the terminal, the generalised widget panel.
- `overlay` — a layer over the pane, as editor and viewer are today.

The user can move a surface between placements; the emitter's choice is a default.

### 6. The live shelf

The pinned strip also carries what BeagleTerm itself knows is live: a running execution block or a
responding agent that has scrolled out of view gets a one-line stub there (name, state ring, last
output line, jump). It leaves when the block ends or scrolls back into view. This is the answer to
"never lose a running process to the scroll", and it uses the same strip as posted summaries.

### 7. Focus and keyboard

A surface can take focus. While focused, keys go to its keymap first (declared `actions[].key`),
then to pane navigation. One chord returns focus to the terminal. This is a new `surface` context
in `keybindings.svelte.ts`, beside the existing `blocks` context. A prefix key and command palette
(competitive-gaps item 4) sit on top of this and are not part of this plan's first three phases.

## Security

The threat model in `AGENTS.md` holds: an authenticated client, and now also any program whose
bytes reach a PTY, including one on a remote host.

- A surface never runs a command by itself. A `command` effect shows the exact command line and
  needs a user keypress; it is typed into the owning session, never executed out of band.
- Every surface shows its emitter (process name, host) and cannot change that.
- Tier 1 `markdown` is sanitised (DOMPurify is already loaded for the markdown renderer); no raw HTML.
- `frame` content gets a sandboxed iframe with no same-origin access and only the scoped API.
- Bounds before allocation: payload size, surface count per process, update rate. A flood coalesces
  and never blocks a PTY read loop.
- `open` effects on files go through the existing `file.*` rules; on URLs through the browser panel.
- The GUI WebSocket gets a token before any new outside-facing API ships.
- Message names follow `domain:action`; replies echo ids (`RequestIds`); errors are allowlisted.

## Worked examples

**Claude's mid-task summary.** Claude calls `note_pin {id: "progress", markdown: "…"}`. The daemon
stores a `markdown` surface, placement `pinned`, owner = that chat. It appears in the chat's pinned
strip. A later call with the same id replaces it. The `beaglectl skill` and hooks installers tell
the agent the tool exists. Works for a PTY-hosted `claude` too (same MCP server).

**Git.** `git status` in a terminal already spawns a git panel. The panel becomes a focusable
surface with a keymap (stage, unstage, discard, commit, diff, next/previous file) and refreshes
from `filetree.watch` events instead of only on demand. The widget-panel store's binding becomes
"a node plus a kind", with git's `(sessionManagerId, repoPath, kind)` as one instance of it. Git is
the reference client: if it needs something the public contract lacks, the contract is wrong.

**agnt.** Over the socket, agnt posts an incident list (`list` with `open` and `event` actions),
proxy and script status (`table`), and registers its scripts and proxies as lineage nodes under the
terminal it was started from. Its PTY overlay is not needed inside BeagleTerm; a host mode in agnt
that skips the overlay and reports here is a change in that repo. A browser panel for an
agnt-managed app loads through agnt's proxy so the page carries agnt's instrumentation once;
`BrowserProxy` stays for pages agnt does not manage. Delivering an incident into an agent is a user
act or a per-session policy, shown with provenance.

**lci.** Search results as a `list` or `tree` with `open` actions; a `frame` for the call graph.

**PowerShell help for agents.** Two MCP tools on the session's host: `command_help` (`Get-Help`,
syntax, parameters, examples, with a `--help` fallback for native commands) and `command_complete`
(the existing `sm:completions` path). They run on a runspace other than the session's own, so a
running command does not answer "busy" — the spare-host pool is the candidate, **audit** whether a
read-only borrow is safe there.

**Subagents.** The agent stream is normalised in the daemon into one vocabulary (turn, tool call,
subagent start/stop, permission request), so a subagent is a lineage node whether it came from
Claude's `parent_tool_use_id`, an ACP nested update or a Copilot SDK event. "Pull it out" creates a
`panel` surface bound to that node; the inline tool call keeps a stub that points at it. This moves
Claude's stream parsing out of `claude-messages.ts`; it is the largest single change in the plan.

**Related processes.** ACP advertises `terminal/*` so an ACP agent's shells are managed processes
with a parent. Claude and Copilot are steered to `run_command` through the installed skill. Either
way the process is a lineage node and gets a `panel` or dock card.

**Remote like local.** Surfaces, lineage and help live in the daemon, so they are remote by
construction. What remains: a browser panel takes "port N on this session's host" and resolves the
forward itself; forwards are re-established on reconnect without the user. SQL beyond read-only
SQLite (Postgres, MySQL, writes) is a separate decision with its own security review.

## Work, in order

Each phase ends with E2E on local, WSL and SSH — unit tests alone do not accept it.

1. **Surface core + pinned summary.** Daemon store and handler, `OSC 1337 BeagleSurface`,
   `note_pin` / `surface_post` in `beaglectl mcp`, the pinned strip, `markdown` kind, persistence as
   an attachment, the live shelf stubs. WebSocket token.
2. **Lineage.** `parentId` / `role` on `ProcessModel`, `BEAGLE_PARENT_ID`, surface ownership by
   node, goto overlay and dock grouped by parent.
3. **Generic panel binding + git keyboard panel.** Widget panels bound to a node; `surface` keymap
   context; git panel actions and watch-driven refresh; remaining tier 1 kinds and tier 2 actions.
4. **Socket carrier and `frame`.** `surface.*` in `beagle-terminal.kdl` and the six SDKs; event
   delivery back to the emitter; sandboxed frame with the scoped API. agnt and lci clients (work in
   those repos).
5. **Agent-event normalisation.** Subagent nodes, pull-out panels, ACP `terminal/*`.
6. **Help tools, forward-aware browser panel, database as a panel.**
7. **Outside-client event subscription**, then pane tree or floating panels, prefix key, palette.

## Open questions

- Pane tree (tmux-style) or strips plus dock plus floating panels? Surfaces work with either.
- Is agnt a hard dependency for dev-process panels when `.agnt.kdl` exists? Recommended: yes, with
  plain process panels otherwise.
- Where a `browser_*` verb is answered on an agnt-proxied page: agnt's bridge or ours.
- `frame` for a remote emitter: the content must be served from somewhere the GUI can reach.
  `iframe.request` today allows `srcdoc` or a localhost URL; a remote tool needs `srcdoc` or a
  forwarded port.
- OSC payload cap. Windows ConPTY and some SSH paths truncate long sequences; measure before fixing
  a number.
- Whether pop-out windows are possible at all: the app uses a single `PhotinoWindow` and nothing
  opens a second one today.
- Database writes and non-SQLite engines.
