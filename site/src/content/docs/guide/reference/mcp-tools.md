---
title: BeagleTerm MCP tools for coding agents
description: Look up every MCP tool the bctl mcp server gives a coding agent, grouped by terminals, operations, messages, notices, surfaces, desktops and fleet.
head:
  - tag: title
    content: MCP tools for coding agents - by group | BeagleTerm
---

`bctl mcp` is a Model Context Protocol server over standard input and output that exposes BeagleTerm's MCP tools to coding agents. Through it, an agent can drive terminals, run operations the session server owns, message peer agents, post notices and interviews to your Inbox, manage desktops and surfaces, and coordinate fleet resources. Tool descriptions call the session server the daemon; they are the same thing.

## Register the BeagleTerm MCP server

Claude Code inside a BeagleTerm terminal needs no registration: it loads the bundled `beagleterm` agent plugin through `CLAUDE_CODE_PLUGIN_DIRS` without editing your config (`BEAGLE_AGENT_PLUGIN=off` turns this off). Other agent CLIs need `bctl agents setup`, below.

To register `bctl mcp` explicitly with Claude Code:

```bash
claude mcp add beagleterm -- bctl mcp
```

For clients that use an `mcpServers` JSON configuration, add this stdio entry:

```json
{
  "mcpServers": {
    "beagleterm": {
      "command": "bctl",
      "args": ["mcp"]
    }
  }
}
```

To install the bundled plugin and skills for Claude Code offline, run `bctl plugin install`. To register the MCP server and skills with other agent CLIs (`codex`, `opencode`, `gemini`, `copilot`, or `all`), run `bctl agents setup --agent <name>` (add `--dry-run` to preview). See [Agent plugin and MCP server](../../agents/plugin/) for each CLI's config file and [bctl commands](../bctl/#mcp) for the flags.

In every table below, the **Hint** column marks tools that are `read-only` or `destructive`; a blank cell means the tool carries neither hint. A tool with no hint can still change state: `terminal_send` types into a terminal and `run_command` starts a process.

## Terminals

Tools for inspecting and driving PTY terminals owned by the session server.

| Tool | Hint | Summary |
| --- | --- | --- |
| `terminal_list` | read-only | List live terminals on the daemon and their activity state (`needs-input`, `working`, `idle`); filter with `needs_input`. |
| `terminal_read` | read-only | Read a terminal's visible screen as plain text, including full-screen programs. |
| `terminal_send` | | Type text into a terminal (`enter=true` appends Enter; supports `force`). |
| `terminal_key` | | Press named keys in order (`enter`, `esc`, `tab`, `space`, `backspace`, `delete`, arrows, `home`, `end`, `pgup`, `pgdn`, `ctrl-<letter>`). |
| `terminal_wait` | read-only | Block until a terminal reaches `needs-input`, `working`, `idle`, or `exited` (`after_change=true` waits for a transition first; up to 600s). |
| `terminal_watch` | read-only | Long-poll for screen or state changes, returning the screen, `changedRows`, cursor, state, and exit status (pass `since` on subsequent calls). |
| `terminal_kill` | destructive | End a terminal and its process (supports `force`). |
| `terminal_rename` | | Set a terminal's display name on its daemon (shown in tabs, Inbox, phone, and `terminal_list`). |
| `shells_list` | read-only | List the Windows shells a WSL host can open (PowerShell 7, Windows PowerShell 5.1, and Command Prompt), or report why one is unavailable. |
| `leftover_list` | read-only | List processes left running by ended agents or terminals, each marked `clear` (the server ends it), `detached` (left alone while it works) or `unproven` (left alone), and the last ones the server ended. |
| `leftover_reap` | | Immediately end every leftover process that `leftover_list` marks `clear`, leaving the others alone. |
| `container_list` | read-only | List the host's running containers, whether each is in use, idle, or due to be stopped, and why, along with those the session server stopped. |
| `container_start` | | Start a container or compose project that the session server stopped because nobody used it, and return once its health check passes. |
| `terminal_split` | | Show a terminal beside the foreground one (`off=true` closes), or start an agent `template` with a `task` in a new pane beside yours. |

## Operations, templates, and secrets

Tools for commands that outlive the chat and the window, for the host's agent templates, and for the names of stored secrets.

| Tool | Hint | Summary |
| --- | --- | --- |
| `run_command` | | Start a command array or agent `template` + `task` in the session server with optional `wait`, `secrets`, `tags`, `report_to`, `end_with_parent`, `long_lived`, and `rerun` (run it again by itself if the session server stops while it runs; off by default). |
| `operation_get` | read-only | Read an operation's state, exit code, and output tail by `id`. |
| `operation_wait` | read-only | Block until an operation finishes or `timeout_seconds` passes (default 120, max 600); keeps waiting across a session-server replace. State `cut-off` means the session server stopped while it ran and it was not run again. |
| `operation_cancel` | destructive | Stop a running operation by `id` (supports `force`). |
| `templates_list` | read-only | List agent templates on the host (name, description, command, abridged role, and any file problems). |
| `secret_list` | read-only | List keys stored in **Settings > Secrets** that the host holds (names, aliases, delivery, and expiry; never values). |

## Messaging

Tools for mailbox and typed process-to-process messaging across terminals and hosts.

| Tool | Hint | Summary |
| --- | --- | --- |
| `process_list` | read-only | List messageable processes on this daemon (address, window, kind, state, unread count, agent CLI); `all_hosts=true` lists every host the open window reaches. |
| `message_send` | | Send a `mailbox` (default) or `typed` message to `%N`, `processId`, `@N`, `*`, unique name, or `host/target` (supports `reply_to`, `when_ready`, `interrupt`, `no_ping`, `force`). |
| `message_read` | | Read your mailbox oldest first (removes messages unless `peek=true`; `wait_seconds` up to 600 blocks until mail arrives). |
| `message_deliver` | | Place one message into a terminal's mailbox without typing (by `processId`, OS PID, name, `self`, or `host/target`), with a tool `label`. |
| `message_status` | read-only | Check delivery status (`queued`, `read`, `dropped`, `unknown`) for sent `messageId`s, including `host/mN` IDs. |
| `message_ack` | | Remove handled messages from your mailbox by `ids` or `all=true` after a `peek=true` read. |

## Notices

Tools for posting status updates, answers, and single-decision questions to the project notice queue and Inbox.

| Tool | Hint | Summary |
| --- | --- | --- |
| `notice_post` | | Post an `update`, `answer`, or `action` notice (markdown `body`, `html`, or `html_file`, optional `actions` or `question` options) and optionally wait with `wait_seconds`. |
| `notice_wait` | read-only | Wait up to 600s for the user to answer a posted notice question or press one of its action buttons. |
| `notice_list` | read-only | List notices in the project's queue newest first (supports `project`, `all`, `unread`, and `limit`). |
| `notice_takeover` | | Ask the user whether you get the open questions, unread answers and messages of an agent that ended, because you go on with its work. The user decides on a card that names both agents. |

## Interviews

Tools for multi-round structured decision pages beside the terminal.

| Tool | Hint | Summary |
| --- | --- | --- |
| `interview_ask` | | Present a round of question cards (`choice`, `multi`, `text`, `confirm`, `scale`, `rank`, `buckets`, `pickorder`, `statechart`, `tree`, `chart`, `sketch`) and wait for answers. |
| `interview_summary` | | Show editable summary lines with provenance tags and wait for the user to confirm or request revisions. |
| `interview_done` | | End the interview page with a closing line; the decision log stays visible. |

## Surfaces and widgets

Tools for rich panels beside a terminal and live published widgets.

| Tool | Hint | Summary |
| --- | --- | --- |
| `surface_post` | | Show a rich surface (`markdown`, `table`, `chart`, `form`, `list`, `progress`, or sandboxed HTML `frame`) at `panel`, `pinned`, `overlay`, or `inline` with optional `actions`. |
| `surface_update` | | Update fields (`data`, `title`, `actions`, `placement`, `state`: `fresh` \| `stale`) of a posted surface in place. |
| `surface_close` | destructive | Remove a surface you posted (or, with `owner`, one left behind by an exited terminal). |
| `note_pin` | | Pin or replace a short markdown progress note at the top of your terminal or chat. |
| `surface_wait_event` | read-only | Block up to 600s for a button press, form submission, frame action, or dismissal on your surfaces. |
| `surface_ask` | | Post a surface (default `markdown` with Approve / Request changes) and wait up to 600s for the user's answer in one call. |
| `widget_publish` | | Publish or update a validated live `table`, `list`, or `chart` widget above your terminal under a stable `name`. |
| `widget_remove` | | Remove a widget published with `widget_publish`. |
| `widget_get` | read-only | Read the JSON data behind a widget shown in the running GUI window by widget `id`. |

## Desktops

Tools for managing desktop tabs, dock columns, and pane layout on this host or across hosts via the open window.

| Tool | Hint | Summary |
| --- | --- | --- |
| `desktop_list` | read-only | List desktops owned by this host's daemon and `elsewhere` desktops reported by the open window. |
| `desktop_new` | | Create a new desktop on this host (appears as a tab in open windows without stealing focus). |
| `desktop_rename` | | Rename a desktop. |
| `desktop_close` | | Detach a desktop tab while its terminals keep running. |
| `desktop_attach` | | Reattach a closed desktop as a tab with everything it holds. |
| `desktop_shutdown` | destructive | End a desktop and everything running in it (this host's desktops only). |
| `desktop_move` | | Move a terminal to another desktop (relayed through the open window across hosts). |
| `desktop_dock` | | Dock a terminal into a column (`preview`, `compact`, ID, or 1-based position), or return it as a pane with `undock=true`. |
| `desktop_pin` | | Pin a terminal's size on desktop resize (`size` 1–100), or unpin with `off=true`. |
| `desktop_focus` | | Bring a desktop or terminal forward in the window (switches tab only if the window has focus). |
| `desktop_split` | | Show a terminal beside or below (`down=true`) another terminal in the window, or close the split with `off=true`. |

## Events

Tools for watching daemon activity without polling loops and emitting custom events.

| Tool | Hint | Summary |
| --- | --- | --- |
| `events_watch` | read-only | Long-poll for daemon events (`selectors`, `types`, `since_id`, `wait_seconds` up to 300, `max_events` up to 500); pass `lastId` back as `since_id` so nothing is missed. |
| `events_emit` | | Emit a custom event (`name` and optional JSON `payload` up to 4 KB) about your terminal for scripts and agents watching with `events_watch`. |

## Backlog

Tools for queueing project agent sessions (`claude` or `agy`) and connecting external task sources.

| Tool | Hint | Summary |
| --- | --- | --- |
| `backlog_add` | | Queue a new agent session (`prompt`, optional `project`, `cwd`, `agent`, `model`, `effort`, `title`, `priority`, `desktop`, `estimate`, `source`). |
| `backlog_list` | read-only | List queued and active agent sessions grouped by project (`all=true` includes finished items). |
| `backlog_remove` | destructive | Remove an item from the backlog (a running agent keeps running). |
| `backlog_reorder` | | Move a queued item above `before_id` or to `position` (`top` or `bottom`) of its priority. |
| `backlog_set_plan` | | Give an entered item its plan (`commit`, `summary`, `touches`, `testedBy`, `questions`), which makes it ready to run when it fits the code and the other items. |
| `backlog_plan` | read-only | When each queued and running item is likely to start and end, and what a move would make earlier and later. Changes nothing. |
| `backlog_plan_now` | | Have an entered item's plan written before the others. |
| `backlog_start` | | Start a ready item before the others, as soon as there is room. |
| `backlog_hold` | | Put a ready item back to entered so that it doesn't start, or let it go on (`held=false`). |
| `backlog_done` | | Say that an ended item's work is on main, or was given up, so that others may change its files. |
| `backlog_plan` | read-only | Estimate start and end ranges for queued and running backlog items from earlier runs, or preview a move (`move_id` with `before_id` or `position`) without changing anything. |
| `project_work` | read-only | List a project's open pull requests with their checks, open issues, recently merged pull requests, and open worktrack tasks. |
| `project_attention` | read-only | Report what waits for the user on a host or in one project (`needsYou`), and what an agent should pick up (`forAgents`). |
| `backlog_pause` | | Pause starting queued items globally or for one `project` (running agents continue). |
| `backlog_resume` | | Resume starting queued items after `backlog_pause`. |
| `backlog_retry` | | Re-queue a failed or finished item. |
| `backlog_clear` | destructive | Clear finished and failed items globally or for one `project`. |
| `backlog_source_list` | read-only | List configured external task sources, their last pull results, and available adapter kinds. |
| `backlog_source_add` | | Connect an external tracker adapter (such as `worktrack`) to import ready tasks into a project's backlog, with `agent`, `model`, `effort` and tag `rules`. |
| `backlog_source_update` | | Change which agent, model and effort later imports of a source start on. |
| `backlog_source_remove` | destructive | Stop importing from a source and remove its queued items (refused while one is running). |

## Fleet and provenance

Tools for shared machine leases, `tman` capacity reservations, and process provenance. Fleet tools always dial this terminal's own daemon and do not take a `host` argument.

| Tool | Hint | Summary |
| --- | --- | --- |
| `fleet_lease` | | Request or continue waiting on a shared machine lease by resource name or kind (holds for `hold_minutes` and ends on release or terminal exit). |
| `fleet_renew` | | Extend one or all leases held by this terminal by `hold_minutes` (1–720, default 30). |
| `fleet_release` | destructive | Release one or all leases held or queued by this terminal. |
| `fleet_status` | read-only | List shared machines, current holders, waiting queues, and which leases belong to this terminal. |
| `machine_outlook` | read-only | Show each machine's free cores and memory, what runs and waits there with estimated times, and any maintenance in the next 7 days. |
| `fleet_allocation` | read-only | Show every machine's `tman` queues, active allocations, agent holds, reservations, leases, and physical hosts. |
| `fleet_stats` | read-only | Show per-host daily build, test, and CI statistics (runs, failures, CPU-hours, queue wait, utilisation, trend; default 14 days). |
| `fleet_reserve` | | Book capacity (`kind`, optional `machine`, `queue`, `cores`, `mem_mb`, `slots`, `reason`, `wait_seconds`) in a machine's `tman` queue. |
| `fleet_unreserve` | destructive | End one or all reservations made by this terminal. |
| `fleet_cancel` | destructive | Cancel an allocation (`allocation_id`, optional `machine`) owned by this terminal or its agent session. |
| `fleet_prio` | | Set a waiting run's priority (`allocation_id`) or a project's (`project`: its waiting runs and future runs), `priority` -9..9. Agents may only lower their own runs and their own project, never above the current priority. |
| `fleet_overuse_reply` | | Reply to an overuse incident (`incident`, `action`: `killed` \| `finishing` \| `fixed-future` \| `restarting` \| `needs-user`, optional `note`). |
| `provenance_of` | read-only | Identify which BeagleTerm terminal (project, agent, pane, desktop, and SSH hop chain) started a `pid` or `run_id` on `host`. |

## Window UI, PowerShell, and HTTP

| Tool | Hint | Summary |
| --- | --- | --- |
| `ui` | | Drive window overlays and browser panels through `{domain, cmd, args}`: domains `editor`, `viewer`, `panel`, `chat`, `overlay`, `dock`, `window` (`screenshot` returns an image block), `browser` (includes `watch`), and `help` to list every command signature. |
| `powershell_exec` | | Run a PowerShell command in the window's session and return text lines, errors, and typed objects as JSON. |
| `powershell_var` | read-only | Read a PowerShell variable (without `$`) from the window's session as JSON. |
| `gui_status` | read-only | Read the window's active terminal status (working directory, git branch and state, running state). |
| `user_formats` | read-only | Return the user's locale, time zone, 12 or 24 hour clock, and first day of the week for writing times to them. |
| `http_request` | | Pre-fill the HTTP request panel from `curl`/`wget` `args` or a structured request, or send it directly with `send=true` (supports `{{secret:NAME}}`). |

## Menu actions, status bar, and serving

These tools add commands to the window's menus, put a line on the status bar, and start a folder's dev server.

| Tool | Hint | What it does |
| --- | --- | --- |
| `action_register` | | Add a menu or palette command. Supply `id`, `title`, `targets`, and `command` (an argument list run in the chosen folder). The command is removed when this terminal ends unless `install` keeps it across restarts. |
| `action_list` | read-only | List the commands available in the menus and command palette on this host, and with `path` report whether each command applies to that folder. |
| `action_run` | | Run a menu action by `id` from `path`, with `wait_seconds` (up to 600) to wait and return its result. |
| `action_remove` | destructive | Remove an installed command or one this terminal registered; a bundled command is hidden, not removed. |
| `status_set` | | Put or replace a status-bar line (`key`, `text` up to 80 characters, tooltip `title`, `tone`, and `click` command) until `status_clear` removes it or the terminal ends. |
| `status_list` | read-only | List every status-bar item on this host, both those coming from terminals and those coming from Settings. |
| `status_clear` | | Remove this terminal's item from the status bar by `key`, clearing the short line added with `status_set`. |
| `serve_list` | read-only | List how a folder or `.html`/`.svg` page at `path` can be served, including dev-server commands from its config, a static server, and which already run. |
| `serve_run` | | Start a `serve_list` entry (`path`, `entry`) as an operation unless already running, wait until it listens (`timeout` 1 to 180 seconds, default 60), and return its URL. |

## Checks, activity, shutdown, and capabilities

| Tool | Hint | Summary |
| --- | --- | --- |
| `checks_get` | read-only | Read build, test, and lint results recognised by the daemon (state, counts, file:line diagnostics, failed tests). |
| `check_report` | | Report build, test, or lint results to the Checks panel from a report file (TRX, JUnit XML, Vitest/Jest JSON, ESLint JSON) or explicit diagnostics. |
| `activity_report` | | Report your own terminal's `state` (`needs-input`, `working`, `idle`), `status` line, and up to 4 clickable status `badges`. |
| `shutdown_status` | read-only | Check whether this host's session server has a pending stop or replace countdown and each terminal's state. |
| `shutdown_announce` | | Operator/user only (refused for terminal agents): warn terminals and start a session-server shutdown or replace countdown. |
| `shutdown_cancel` | | Operator/user only (refused for terminal agents): cancel a pending shutdown countdown before it proceeds. |
| `beagleterm_capabilities` | read-only | Report `bctl`'s version, verbs, and MCP tools, session-server reachability and features, and whether a window is reachable. |

## When a tool is refused: holding and `force`

The session server enforces ownership on terminals and operations. If another client holds a terminal when an agent calls `terminal_send`, `terminal_key`, `terminal_kill`, `operation_cancel`, or `message_send` (in `typed` mode), the daemon refuses the call and returns a tool error (`isError: true`) naming the holder.

- **Held by another agent:** tell the user which agent holds it. If the user agrees, retry with `force` set to the holder's client ID from the error message.
- **Held by the user's window:** pass `force: "user"` (only after the user agrees) to ask the user to allow the action inside the BeagleTerm window.

## The `host` argument

Most daemon-backed tools accept an optional `host` argument (`wsl://[Distro]` or `ssh://[user@]host[:port]`). When `host` is omitted, `bctl mcp` uses `BEAGLE_HOST` if set, otherwise the local host's session server.

Exceptions that do not take a daemon `host` argument (or scope it differently):

- **Window control-socket tools** (`powershell_exec`, `powershell_var`, `widget_get`, `gui_status`) take an optional `session` ID on the running GUI window instead.
- **`terminal_split`** acts on the running window (or this agent's own daemon when starting a `template`).
- **Fleet tools** (`fleet_*`) always dial this terminal's own daemon so leases and reservations bind to the calling terminal's token.
- **`provenance_of`** uses `host` to name the machine where the queried `pid` or `run_id` runs, while dialling this terminal's daemon.
