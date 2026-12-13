---
title: beaglectl commands
description: Look up every beaglectl command for terminals, operations, desktops, messages, fleet, secrets and the web host, with --host and exit codes. Grouped by task.
head:
  - tag: title
    content: beaglectl commands - reference and exit codes | BeagleTerm
---

`beaglectl` is the command-line client for BeagleTerm's session server and desktop window. This page lists the beaglectl commands by task.

- **Window closed:** commands that talk to the session server, such as listing and reading terminals or running operations, still work, and reach WSL and SSH hosts with [`--host`](#targeting-another-host---host).
- **Window open:** commands that act on the desktop window, such as opening an editor or browser panel, need it.

Run `beaglectl <verb> --help` or `beaglectl <verb> help` for subcommand details. Flag and variable names call the session server the daemon; they are the same thing.

Three read-only commands to start with:

```bash
beaglectl capabilities       # what this beaglectl, the session server and the window support
beaglectl term list          # live terminals and their state
beaglectl op list --running  # running operations
```

| Area | Commands |
| --- | --- |
| [Terminals](#terminals) | `term`, `tmux`, `tag`, `top` |
| [Operations and checks](#operations-and-checks) | `op`, `templates`, `check` |
| [Desktops and window](#desktops-dock-and-window-overlays) | `desktop`, `dock`, `open`, `browser`, `editor`, `viewer`, `panel`, `chat`, `overlay`, `window`, `screenshot`, `edit`, `docs`, `http` |
| [Activity and resume](#activity-hooks-and-resume) | `activity`, `hooks`, `resume` |
| [Messages and questions](#messaging-questions-notices-surfaces-and-widgets) | `msg`, `ask`, `notice`, `interview`, `surface`, `widget` |
| [Agents and MCP](#agents-plugin-skills-and-mcp) | `mcp`, `plugin`, `agents`, `skill` |
| [Web host](#web-host) | `web` |
| [Fleet and backlog](#fleet-provenance-and-backlog) | `fleet`, `provenance`, `backlog` |
| [Secrets](#secrets) | `secret` |
| [Session and diagnostics](#session-diagnostics-and-utility-commands) | `exec`, `var`, `list`, `status`, `send`, `report`, `project`, `events`, `shutdown`, `paths`, `capabilities`, `version`, `help` |
| [Remote hosts](#targeting-another-host---host) | `--host`, `BEAGLE_HOST` |
| [Exit codes](#beaglectl-exit-codes) | `0`, `1`-`4`, `124`, `125`, `130`, child exit codes |

## Where it is installed and how it finds the server

Terminals that BeagleTerm starts add the directory holding `beaglectl` to `PATH`.

| Installation | Where `beaglectl` is |
| --- | --- |
| Windows installer (Setup.exe) | `%LOCALAPPDATA%\BeagleTerm`, beside `BeagleTerm.exe` |
| Windows portable zip | Beside `BeagleTerm.exe` in the extracted folder |
| Linux release archive | `~/.local/opt/BeagleTerm` if you follow the install steps |
| WSL or SSH host | Inside the deployed session-server payload |
| Source build | Not placed beside the session server; run `go build` in `tools/beaglectl` |

You can also [install beaglectl on its own](../../install/#beaglectl-on-its-own).

How `beaglectl` locates endpoints:

- **Session server:** checks `BEAGLE_DAEMON_SOCKET` first (with `BEAGLE_DAEMON_KEY`, or reads `<socket>.key` beside it), then the local discovery file `local-server.info`, then the well-known `session-server` socket in the runtime directory. That directory is `$XDG_RUNTIME_DIR/beagle-term<suffix>` when `XDG_RUNTIME_DIR` is set, else `<temp>/beagle-term-<UID|user><suffix>`. `<suffix>` is `-<name>` when `BEAGLETERM_INSTANCE=<name>` is set, and empty otherwise.
- **Window control socket:** reads `BEAGLE_CONTROL_SOCKET` and `BEAGLE_CONTROL_KEY` (exported into BeagleTerm terminals), else the `control.json` file in the state directory (`beaglectl paths` prints it), for commands that talk directly to the GUI window (`exec`, `var`, `list`, `status`, `widget <id>`, `report`, `send`, and `term split` without `--template`).
- **Program Question / Edit endpoint:** reads `PROGRAM_QUESTION_SOCKET` and `PROGRAM_QUESTION_TOKEN` for `ask` and `edit`.

Two shared flags, and the commands that accept them:

| Flag | Accepted by | Effect |
| --- | --- | --- |
| `--pretty` | `term`, `op`, `check`, `templates`, `desktop`, `activity`, `browser`, `http`, the overlay commands (`editor`, `viewer`, `panel`, `chat`, `overlay`, `dock`, `window`, `screenshot`), and the window-control commands `exec`, `var`, `list`, `status`, `widget <id>`, and `send` | Pretty-print JSON output. |
| `--session <id>` | `exec`, `var`, `status`, and `widget <id>` only | Target a specific GUI session ID. |

Special invocation names and shorthands:

- `beaglectl <url>` opens `<url>` through `open` (Linux terminals set `BROWSER=beaglectl`).
- Running the binary as `tmux` (from `tmux-shim/`) invokes the built-in `tmux` personality.
- Running the binary as `program-ask` invokes `ask`.
- Running the binary as an askpass helper under `secret run --askpass` answers `ssh`, `sudo -A`, or `git` prompts.

See [Environment variables](../environment/) for the full list of variables.

## Targeting another host (`--host`)

These commands accept `--host`:

- **Terminals and desktops:** `term`, `desktop`, `activity`, `tag`, `top`.
- **Operations and projects:** `op`, `check`, `project`, `backlog`, `templates`.
- **Messages and displays:** `msg`, `notice`, `surface`, `interview`, `widget publish|remove|list`, `docs`, `http`.
- **Server:** `events`, `shutdown`, `capabilities`, `secret list|has`.
- **Window commands:** `dock`, `editor`, `viewer`, `panel`, `chat`, `overlay`, `window`, `screenshot`, and `browser watch`, besides `desktop`, `docs`, and `http` above.

Exceptions:

- `fleet` and `provenance` do not take `--host`: both dial this terminal's own daemon (`provenance` names the host to search as its first argument).
- `secret run`, `set`, `import`, `restore`, `backup-status`, and `backup-hook` refuse `--host`; they work on this host only.
- `term split` without `--template` acts on the running window.
- `activity status` writes an escape sequence to the terminal and connects to no daemon.
- `open`, `edit`, and every `browser` verb except `watch` do not take `--host`. `open` and `browser` go through this host's session server; `edit` uses `PROGRAM_QUESTION_SOCKET`.
- `mcp` takes no `--host`; its tools take a `host` argument instead.

```bash
beaglectl term list --host wsl://Ubuntu
beaglectl op start --host ssh://dev@build-box:2222 --cwd /srv/app -- make test
```

Accepted URI forms are `wsl://[Distro]`, `ssh://[user@]host[:port]`, and `workspace://[user@]host[:port]`. `BEAGLE_HOST` sets the default when `--host` is omitted. Remote hosts are reached through the deployed session server's `--attach` relay over `wsl.exe` or `ssh`.

## Terminals

### `term`

Inspect and drive terminals owned by the session server. Every subcommand works with the window closed except `term split` without `--template`, which shows a split in the running window.

| Command | Effect |
| --- | --- |
| `beaglectl term list [--needs-input]` | List live terminals on the daemon and their state (JSON). |
| `beaglectl term read <id> [--json]` | Print the visible terminal screen as plain text (or JSON). |
| `beaglectl term send <id> [--enter] [--force <clientId>\|user] [--] <text>` | Type text into a terminal. `--enter` appends Enter; after `--`, every argument is literal text. If another client holds the terminal it refuses; `--force user` asks the user in the window, who can still deny it. |
| `beaglectl term key <id> <key>... [--force <clientId>\|user]` | Press named keys (`enter`, `esc`, `tab`, `space`, `backspace`, `delete`, `up`, `down`, `left`, `right`, `home`, `end`, `pgup`, `pgdn`, `ctrl-<letter>`). |
| `beaglectl term wait <id> --until <needs-input\|working\|idle\|exited> [--timeout <s>] [--after-change]` | Block until the terminal reaches a state (`--after-change` waits for a state transition first). |
| `beaglectl term watch <id> [--json] [--styles] [--count N] [--timeout <s>]` | Stream a terminal's screen as a snapshot followed by deltas, state changes, and exit. |
| `beaglectl term kill <id> [--force <clientId>\|user]` | End a terminal (`--force user` asks the user in the window). |
| `beaglectl term create --readonly --from-stdin [--title T] [--desktop D] [--cols N] [--rows N] [--close-on-eof \| --keep]` | Open a read-only terminal streaming `stdin`; prints its ID. |
| `beaglectl term rename <id> <name...>` | Name a terminal on its daemon (shown in tabs, Inbox, and phone). |
| `beaglectl term split [<id>] [--off]` | Show a terminal beside the foreground one in the running window (`--off` closes the split). |
| `beaglectl term split --template <name> [--name <title>] [--cwd <dir>] [--down] "<task>"` | Start an agent template in a new pane beside this terminal. |

### `tmux`

`beaglectl tmux <tmux command>` runs BeagleTerm's built-in tmux against the session server's panes. Terminals find it first on `PATH` as `tmux`, with `TMUX` and `TMUX_PANE` set.

| Task | Commands |
| --- | --- |
| Create panes and sessions | `split-window`, `new-window`, `new-session -d` |
| Inspect | `capture-pane`, `list-panes`, `list-windows`, `list-sessions`, `display-message -p`, `show-options`, `has-session` |
| Arrange panes | `select-layout`, `select-pane`, `resize-pane`, `swap-pane`, `break-pane`, `join-pane`, `move-pane` |
| Control panes and windows | `send-keys`, `rename-window`, `respawn-pane`, `kill-pane`, `wait-for` |
| Message other processes | `send-message`, `read-messages` (BeagleTerm extensions) |

Bare `tmux`, attached `new-session`, `attach`, and `-L`/`-S` for another server pass through to real `tmux` when it is installed.

### `tag`

`beaglectl tag <process-id|%N|self> [tag ...] [--remove <tag>]... [--clear] [--host H] [--json]` adds, removes, or clears labels on a terminal (for example `team:x role:y`) for event selectors (`--select tag:...`).

### `top`

`beaglectl top [--once] [--json] [--interval <s>] [--host H]` lists every terminal on the session server with CPU, memory, project, git branch, and listening ports, shown as a table beside this terminal and refreshed every `--interval` seconds (default 2, 0.5–60). `--once` prints one snapshot. CPU and memory show only when `beaglectl` runs on the daemon's host (Linux or WSL).

## Operations and checks

### `op`

Run and track commands in the session server that outlive the calling process and the GUI window.

| Command | Effect |
| --- | --- |
| `beaglectl op start [--host <uri>] [--cwd <dir>] [--report-to <id\|self>] [--end-with-parent] [--once] [--tag <t>]... [--secret <name>]... [--wait [--timeout <s>]] -- <cmd> [args]` | Start a command in the session server. `--wait` mirrors its exit code; `--end-with-parent` stops it with its parent; `--once` prevents re-running after a server replace; `--secret` sets a stored secret in its environment. |
| `beaglectl op start --template <name> [--name <title>] [--cwd <dir>] [--host <uri>] "<task>"` | Start a host agent template with `<task>` passed as one argument. |
| `beaglectl op list [--running]` | List operations known to the session server. |
| `beaglectl op get <id>` | Read an operation's state, exit code, and output tail. |
| `beaglectl op wait <id> [--timeout <s>]` | Block until an operation finishes and mirror its exit code. |
| `beaglectl op cancel <id> [--force <clientId>\|user]` | Stop a running operation. |

`beaglectl wait` is deprecated; use `beaglectl op wait <operation-id>`.

### `templates`

`beaglectl templates [--json] [--host <uri>]` (alias: `template`) lists agent templates configured on the host (name, description, command).

### `check`

| Command | Effect |
| --- | --- |
| `beaglectl check list` | List build, test, and lint results the session server recognised. |
| `beaglectl check get <check-id>` | Read one result: counts, `file:line` diagnostics, and failed tests. |
| `beaglectl check report` | Report a run the session server could not see. |

Run `beaglectl check --help` for flags.

## Desktops, dock, and window overlays

Window commands route through the host's session server to the BeagleTerm window holding your terminal, so they work from WSL and SSH terminals too. The overlay commands (`editor`, `viewer`, `panel`, `chat`, `overlay`, `dock`, `window`, `screenshot`) all accept `--timeout <s>` and `--host`, and their `open`, `list`, `dock move`, and `screenshot` verbs accept `--desktop <id|name>`. `edit` uses `PROGRAM_QUESTION_SOCKET` directly.

### `desktop`

Manage desktops (window tabs) and where terminals sit in panes or the dock, on this host or on other hosts through the open window.

| Command | Effect |
| --- | --- |
| `beaglectl desktop list` | List this host's desktops and those the open window reports from other hosts. |
| `beaglectl desktop new <name...>` | Create a new desktop on this host (appears as a tab in open windows). |
| `beaglectl desktop rename <desktop> <name...>` | Rename a desktop. |
| `beaglectl desktop close <desktop>` | Detach a desktop tab; its terminals keep running. |
| `beaglectl desktop attach <desktop>` | Show a detached desktop as a tab again. |
| `beaglectl desktop shutdown <desktop>` | Stop everything running in a desktop and remove it (this host's desktops only). |
| `beaglectl desktop move <process> <desktop>` | Move a terminal to another desktop (across hosts via the open window). |
| `beaglectl desktop dock <process> [--size N] [--column C]` | Move a terminal into the dock (`--column`: ID, 1-based position, or `preview` / `compact`). |
| `beaglectl desktop undock <process>` | Move a docked terminal back to a pane. |
| `beaglectl desktop pin <process> [--off] [--size N]` | Pin or unpin a terminal's size on desktop resize. |
| `beaglectl desktop focus <desktop\|process>` | Bring a desktop or terminal forward (switches tab only if the window has focus). |
| `beaglectl desktop split <process> [--beside <process>] [--down] [--off]` | Show a terminal beside or below another in the window, or close the split. |

### `dock`

`beaglectl dock list|move|show|hide` lists the dock's columns and docked terminals, moves a terminal to a column (`preview` or `compact`), or shows/hides the dock.

### `open`

`beaglectl open [--panel [--new]|--system] [--json] <url>` opens a URL on the machine running the BeagleTerm window, following **Settings > General > Open web pages in** unless overridden. `--panel` opens a BeagleTerm browser panel (reusing one on the same origin unless `--new`) and prints JSON; `--system` uses the system browser. Localhost ports on a remote host are forwarded first.

### `browser`

`beaglectl browser <verb> [value] [--panel <id>]` drives browser panels in the running window from any host.

Verbs: `open`, `list`, `navigate`, `close`, `present` (`modal|tile|dock|front`), `snapshot`, `click`, `type`, `select`, `press`, `eval`, `text`, `html`, `scroll`, `console`, `network`, `wait_for`, `back`, `forward`, `reload`, `info`, and `watch`. Run `beaglectl browser help` for per-verb flags.

### `editor`

`beaglectl editor open|list|read|write|save|close [<path|id>] [--line N] [--column N] [--desktop D]` manages file editor overlays on this host's files. Relative paths resolve against your working directory. `write` replaces the buffer from `--text` or `stdin` without saving; `close` refuses unsaved buffers.

### `viewer`

`beaglectl viewer open|list|close [<path|id>]` opens, lists, or closes viewer overlays for images, PDFs, markdown, and other files on this host.

### `panel`

`beaglectl panel kinds|open|list|read|refresh|close [<kind|id>] [--repo dir] [--process id]` lists available widget panel kinds (such as git status, log, and branches) and opens, reads, refreshes, or closes them bound to a repository.

### `chat`

`beaglectl chat open|list|close [<acp|copilot|claude|id>]` opens, lists, or closes coding-agent chat overlays.

### `overlay`

`beaglectl overlay list|focus [<id>]` lists everything shown over or beside a desktop (editors, viewers, panels, chats, browser panels, dock) and brings an overlay forward.

### `window`

`beaglectl window screenshot [--out file.png] [--max-width N] [--desktop D]` captures a PNG of the BeagleTerm window only (never the rest of the screen), defaulting to `./beagleterm-<time>.png` at 1600 px max width, and shows a toast naming who took it.

### `screenshot`

`beaglectl screenshot [--out file.png] [--max-width N] [--desktop D]` is shorthand for `beaglectl window screenshot`.

### `edit`

`beaglectl edit [--wait] [+LINE] <file>...` offers files to the user in the window. Without `--wait` it returns at once; with `--wait` (or `-w`) it waits until the user closes each file, so `EDITOR="beaglectl edit --wait"` works with `git`, `crontab`, and agents. In a terminal without the protocol, `--wait` runs `$PROGRAM_EDIT_EDITOR` or `vi` instead. `beaglectl edit --git REV|--against PATH <file>` offers a diff against a Git revision or another file (one file, no `--wait`).

### `docs`

`beaglectl docs [list|view|review] [<file|dir>]` opens plans and developer docs beside the terminal; review actions (**Approve** / **Request changes**) write back to the document.

### `http`

`beaglectl http [--send [--json [--open]]] [--desktop D] [--env NAME] [--host URI] [--] <curl args>` (or `beaglectl http curl <pasted command>` and `beaglectl http wget <pasted command>`) opens the HTTP request panel pre-filled from `curl`- or `wget`-style arguments without sending. `--send` runs the request from this host; `--send --json` prints the response and opens nothing unless `--open` is given.

## Activity, hooks, and resume

### `activity`

| Command | Effect |
| --- | --- |
| `beaglectl activity list [--needs-input]` | List every live process on the daemon and its state. |
| `beaglectl activity status <idle\|working\|done\|blocked\|error\|clear> [--msg T] [--progress N] [--id ID] [--kind permission\|question\|auth] [--app A] [--title T] [--print]` | Emit an in-band OSC 7501 Program Status sequence to the terminal (works on any host with no daemon connection). `--print` writes it to `stdout`; `activity status --query --print` prints the feature-detection query. |
| `beaglectl activity report --state <needs-input\|working\|idle> [--evidence T] [--status T] [--progress N] [--notify T [--notify-title T]] [--process ID]` | Report activity from an agent hook (defaults to `BEAGLE_PROCESS_ID`). |
| `beaglectl activity report --badge k=v [--badge-action k=<id>] [--clear-badge k \| --clear-badges]` | Set or clear up to 4 clickable status badges on your terminal's dock card and desktop row. |
| `beaglectl activity hook <event>` | Claude Code lifecycle hook entry point (`session-start`, `user-prompt-submit`, `pre-tool-use`, `post-tool-use`, `notification`, `stop`, `subagent-stop`). |

### `hooks`

| Command | Effect |
| --- | --- |
| `beaglectl hooks print <claude\|codex\|gemini>` | Print hook configuration so that CLI reports `working`, `needs-input`, and `idle` to BeagleTerm. |
| `beaglectl hooks install <claude\|codex\|gemini> [--dry-run] [--project]` | Merge the hook configuration into that CLI's settings, keeping existing config and saving a backup. `--project` installs into the current repository and works for `claude` and `gemini` only; `codex` has no per-project config and refuses it. |

### `resume`

| Command | Effect |
| --- | --- |
| `beaglectl resume set [--pid N] [--cwd DIR] [--strict] -- PROGRAM [ARGS...]` | Emit OSC 7577 so the session server knows how to restart the program after a daemon restart. |
| `beaglectl resume clear [--pid N]` | Withdraw a previously registered resume command. |
| `beaglectl resume claude-hook` | Claude Code `SessionStart` hook that records `claude ... --resume <session>`. |

## Messaging, questions, notices, surfaces, and widgets

### `msg`

Send messages between processes, to a mailbox or typed into a terminal, on this host or on other hosts connected to the open window. Identity comes from `BEAGLE_PROCESS_TOKEN`.

| Command | Effect |
| --- | --- |
| `beaglectl msg list [--json]` | List every messageable process on this daemon (address, window, state, unread count). |
| `beaglectl msg send <to> <text...> [--typed] [--interrupt] [--no-enter] [--when-ready] [--timeout <d>] [--thread <t>] [--no-ping] [--force <clientId>\|user] [--json]` | Send a message (`-` reads `stdin`). `<to>` is `%N`, `@N`, `*`, `processId`, unique name, or `host/target`. Default mode is `mailbox`; `--typed` types into an idle terminal; `--when-ready` queues typed delivery until the target is ready. |
| `beaglectl msg reply <messageId> <text...> [--typed]` | Reply to a message's sender in its thread (including across hosts). |
| `beaglectl msg peers [--agents] [--json]` | List every process on every host the open window reaches. |
| `beaglectl msg deliver --to <x> [--from-label <tool>] [--thread <t>] [--json] -- <text...>` | Put one message into an agent terminal's mailbox (never typed); `<x>` accepts a `processId`, OS PID, name, `self`, or `host/target`. |
| `beaglectl msg status <messageId...> [--json]` | Check whether sent messages are `queued`, `read`, `dropped`, or `unknown`. |
| `beaglectl msg hook <event>` | Agent plugin Claude Code hook (`session-start`, `user-prompt-submit`, `post-tool-use`, `stop`) that hands unread mail to the agent and acknowledges it. |
| `beaglectl msg recv [--wait <s>] [--max <n>] [--peek] [--json]` | Read (and remove, unless `--peek`) messages from your mailbox. |
| `beaglectl msg peek [--max <n>] [--json]` | Read mailbox messages without removing them. |
| `beaglectl msg ack <messageId...> \| --all` | Remove handled messages from your mailbox. |
| `beaglectl msg wait [--timeout <s>]` | Block until your mailbox has a message. |
| `beaglectl msg channel signal\|wait\|lock\|unlock <name> [--timeout <s>]` | Synchronise on `tmux wait-for`-style named channels. |

### `ask`

`beaglectl ask --title <q> [--option id=label[:detail]]... [--recommend id] [--multi|--text|--confirm] [--timeout <s>]` asks the user a question through the Program Question Protocol and prints their answer (identical to `program-ask`).

### `notice`

`beaglectl notice post|list|withdraw|wait` posts status updates, direct answers, and action questions to a project's notice queue and the Inbox so they are not lost in scrollback. It also lists and withdraws notices and waits for the user's answer. Run `beaglectl notice --help` for flags.

### `interview`

`beaglectl interview ask|wait|summary|done|close` runs multi-round structured decision interviews in a page beside the terminal and returns the user's answers. Run `beaglectl interview --help` for flags.

### `surface`

`beaglectl surface pin|post|ask|wait|close|list|archived` displays markdown notes, tables, charts, forms, lists, progress bars, or sandboxed HTML frames beside the terminal and collects button or form events. `list --archived` and `archived <archiveId>` show closed reviews. Run `beaglectl surface --help` for flags.

### `widget`

| Command | Effect |
| --- | --- |
| `beaglectl widget <id>` | Read widget data from the running GUI window by widget ID. |
| `beaglectl widget publish <name> --json <doc\|-> \| --file <path>` | Publish a live table, list, or chart above the terminal (replaced in place on republish). |
| `beaglectl widget remove <name>` | Remove a published widget. |
| `beaglectl widget list` | List published widgets. |

## Agents, plugin, skills, and MCP

### `mcp`

`beaglectl mcp` starts the Model Context Protocol server on `stdin`/`stdout`. Your agent's MCP client launches it; run by hand, it waits silently for protocol input. See [MCP tools](../mcp-tools/) for every tool it exposes.

### `plugin`

| Command | Effect |
| --- | --- |
| `beaglectl plugin install [--scope user\|project\|local] [--dir <path>] [--dry-run]` | Install the bundled `beagleterm` Claude Code plugin (all skills and `beaglectl mcp`) offline on any host. |
| `beaglectl plugin export [--dir <path>] [--dry-run]` | Write the bundled plugin marketplace files to a directory. |
| `beaglectl plugin path` | Print where the exported plugin goes. |
| `beaglectl plugin list` | List the files in the bundled plugin. |

### `agents`

`beaglectl agents setup --agent <claude|codex|opencode|gemini|copilot|all>[,...] [--scope user|project|local] [--dir <path>] [--dry-run]` registers `beaglectl mcp` and the bundled skills with the selected agent CLIs while preserving existing configuration and saving backups. `--scope local` applies to `claude` only. Run without `--agent`, it prints which agent CLIs are on `PATH`, writes nothing, and exits `1`. See [Agent plugin and MCP server](../../agents/plugin/) for each CLI's config file.

### `skill`

`beaglectl skill print` prints the `beaglectl` skill file; `beaglectl skill install [--dry-run] [--project]` writes `~/.claude/skills/beaglectl/SKILL.md` (or `./.claude/skills/beaglectl/SKILL.md` with `--project`) with a backup.

## Web host

### `web`

Manage the optional `beagle-web` add-on used for [Phone access](../../features/phone-access/). It binds `127.0.0.1` only (default port `5290`) and requires the ASP.NET Core runtime. Set `BEAGLE_WEB` if `beagle-web` is not beside `beaglectl`.

| Command | Effect |
| --- | --- |
| `beaglectl web start [--port N] [--allow-host <name.ts.net:8443>]... [--at-login]` | Start `beagle-web` (`--at-login` also registers it to start at login with the same arguments). |
| `beaglectl web status [--json]` | Report whether `beagle-web` is `running`, `stale`, or `stopped`. |
| `beaglectl web stop` | Stop `beagle-web`. |
| `beaglectl web autostart status\|off` | Show or remove the login autostart entry. |

## Fleet, provenance, and backlog

### `fleet`

Coordinate shared machines and `tman` capacity across a fleet. Leases and reservations belong to the calling terminal and end when released or when that terminal exits.

| Command | Effect |
| --- | --- |
| `beaglectl fleet lease <name\|kind> [--reason r] [--wait 30m] [--hold 30m] [--json] [-- cmd args...]` | Wait for and hold a shared machine (or first free one of `<kind>`). With `-- cmd`, renews every 30s, sets `BEAGLE_FLEET_RESOURCE` and `BEAGLE_FLEET_LEASE`, and releases on exit. |
| `beaglectl fleet renew [lease-id] [--hold 30m]` | Extend one or all leases held by this terminal. |
| `beaglectl fleet release [lease-id]` | Release one or all leases held or queued by this terminal. |
| `beaglectl fleet status [--json]` | Show shared machines, current holders, and waiting queues. |
| `beaglectl fleet resources [list] [--json]` / `add <name> --kind <kind> [--capacity N]` / `remove <name>` | List, register, or remove fleet resources. |
| `beaglectl fleet top [--json] [--watch]` | Show each machine's `tman` queues and active allocations. |
| `beaglectl fleet stats [--days N] [--json]` | Show per-host daily build, test, and CI statistics (default 14 days). |
| `beaglectl fleet reserve --kind <kind> [--machine m] [--queue q] [--cores N] [--mem 2G] [--slots N] [--reason r] [--wait [--timeout 10m]] [--json]` | Book capacity in a machine's `tman` queue for this terminal. |
| `beaglectl fleet unreserve [allocation-id]` | End one or all reservations made by this terminal. |
| `beaglectl fleet cancel <allocation-id> [--machine m]` | Cancel an allocation owned by this terminal or its agent session. |
| `beaglectl fleet overuse reply <incident> --action <killed\|finishing\|fixed-future\|restarting\|needs-user> [--note text]` | Reply to a BeagleTerm overuse alert for a run you started. |
| `beaglectl fleet hook pre-agent\|subagent-stop` | Plugin hooks for subagent fleet accounting (active only when `BEAGLE_FLEET_SUBAGENTS=1`). |

### `provenance`

`beaglectl provenance <host> <pid|run-id> [--json]` traces which BeagleTerm terminal (project, agent, pane, desktop, and host chain) started a process or `tman` run. Use `.` as `<host>` for this machine.

### `backlog`

Queue agent sessions (`claude` or `agy`) for a project; the host's session server starts each when capacity and concurrency limits allow.

| Command | Effect |
| --- | --- |
| `beaglectl backlog add [--project P] [--agent claude\|agy] [--title T] [--cwd DIR] [--priority urgent\|high\|normal\|low] [--desktop D] [--cores N] [--mem MB] [--source KIND:REF] [--url URL] [--json] (-- PROMPT... \| --prompt-file F \| stdin)` | Queue an agent session (up to 16,000 characters) and print its item ID. |
| `beaglectl backlog list [--project P] [--all] [--json]` | List queued and active items by project (`--all` includes finished items). |
| `beaglectl backlog remove <id>` | Remove an item from the queue (running agents keep running). |
| `beaglectl backlog move <id> (--before <id> \| --top \| --bottom)` | Reorder a queued item. |
| `beaglectl backlog pause [--project P]` / `resume [--project P]` | Pause or resume starting queued items (globally or for one project). |
| `beaglectl backlog retry <id>` | Re-queue a failed or finished item. |
| `beaglectl backlog clear [--project P]` | Clear finished and failed items. |
| `beaglectl backlog source add <kind> [--project P] [--agent claude\|agy] [NAME=VALUE...]` / `list` / `remove <id>` | Import ready tasks from an external tracker (such as `worktrack`), list sources, or remove one. |

## Secrets

### `secret`

Use and manage secrets stored in **Settings > Secrets**. There is no command that prints a secret value.

| Command | Effect |
| --- | --- |
| `beaglectl secret list [--json]` | List secrets held on this host (names, aliases, delivery, and expiry; never values). |
| `beaglectl secret has <name>` | Exit `0` if held here by name or alias, `1` if not. |
| `beaglectl secret run [<name>...] [--allow-missing] -- <cmd> [args]` | Run `<cmd>` with the named secrets (or all held secrets) injected under each secret's name and aliases. |
| `beaglectl secret run --askpass <name> [--askpass-user <u>] -- <cmd> [args]` | Answer `<cmd>`'s `ssh`, `sudo -A`, or `git` password prompts using `<name>` without placing it in the environment. |
| `beaglectl secret set <name> [--from-env VAR] [--alias VAR]... [--description d] [--delivery auto\|on-request] [--hosts scope,...] [--replace]` | Store a secret from an environment variable, `stdin`, or a non-echoing prompt (never a CLI argument). |
| `beaglectl secret import <VAR>... [--description d] [--hosts scope,...] [--replace]` | Import environment variables into the vault under their own names. |
| `beaglectl secret git-helper [--secret <name>] [--username <u>] get` | Act as a Git credential helper. |
| `beaglectl secret backup-status [--json]` | Show recovery key, backup folder, last verified backup, and any failure. |
| `beaglectl secret restore <file> [--keep newer\|local\|backup] [--key-from-env VAR] [--replace]` | Restore secrets from a `.btbackup` file. |
| `beaglectl secret backup-hook set <command> [--secret NAME]... [--timeout 5m]` / `show \| clear \| test \| log` | Configure or inspect a hook run after each verified backup (`BEAGLE_BACKUP_FILE`). |

## Session, diagnostics, and utility commands

### `exec`

`beaglectl exec <command>` executes a PowerShell command in the running GUI window's session and prints JSON output.

### `var`

`beaglectl var <name>` reads a PowerShell variable value from the running GUI window's session.

### `list`

`beaglectl list [sessions|bg|jobs]` lists active resources in the running GUI window.

### `status`

`beaglectl status` prints the running window's terminal status (working directory, git state, and whether a command is running).

### `send`

`beaglectl send <type> <json>` sends a raw JSON message over the GUI control socket.

### `report`

`beaglectl report` opens the redacted [Problem report](../problem-report/) form in the running BeagleTerm window.

### `project`

`beaglectl project config [--repo <dir>] [--ask-again] [--json]` prints the repository's `.beagleterm/*.kdl` configuration as the host's daemon reads it (files, trust state, errors, and recognisers).

### `events`

`beaglectl events watch|query|emit` streams, queries, or emits events on this host's session server (terminals, messages, operations, desktops, panes, and custom events). Run `beaglectl events --help` for flags.

### `shutdown`

`beaglectl shutdown status|announce|cancel` checks whether this host's session server is about to stop or be replaced and which terminals are still working; `announce` and `cancel` are reserved for the user and operator. Run `beaglectl shutdown --help` for flags.

### `paths`

`beaglectl paths` prints the settings file, the instance, the runtime (socket) and state directories, and which session server `beaglectl` discovers, then lists the environment variables and settings-file keys that move each location.

### `capabilities`

`beaglectl capabilities [--json] [--host <uri>]` reports this `beaglectl`'s version, verbs, and MCP tools; the session server's version, instance, methods, and features; whether a window is reachable; and which features work on the target host.

### `version`

`beaglectl version` (alias: `--version`) prints the `beaglectl` version.

### `help`

`beaglectl help` (aliases: `--help`, `-h`) prints the command usage summary.

## beaglectl exit codes

The table lists `beaglectl`'s own exit codes. `ask` and `edit` use different codes, and commands that run another program return that program's code; both are described below the table. Know which kind of command you ran before reading a code: `op wait` returns `124` both when the wait times out and when the operation itself exited `124`.

| Code | Meaning | Commands |
| --- | --- | --- |
| `0` | Success, target condition reached, or secret held. | All commands (`secret has` exits `0` when held). |
| `1` | General error, invalid usage (`activity status` exits `2` instead), refusal, secret not held (`secret has`), conflicting secret aliases (`secret run`), or failed delivery (`msg deliver`). | Most commands; `ask` and `edit` use their own codes (below). |
| `2` | Dismissed by the user (`surface ask`, `interview`, `docs review`), missing named secret (`secret run`), unset variable (`secret set`/`import`/`restore`), failing backups (`secret backup-status`), or invalid arguments (`activity status`). | `surface`, `interview`, `docs`, `secret`, `activity status`. |
| `3` | Secret already stored (without `--replace`), undecided restore conflicts, or changes requested (`docs review`). | `secret set`, `secret import`, `secret restore`, `docs review`. |
| `4` | User declined or did not answer the window approval prompt. | `secret set`, `secret import`, `secret restore`. |
| `124` | Timed out before the condition was reached. | `op wait`, `op start --wait`, `term wait`, `term watch`, `msg recv --wait`, `msg wait`, `msg channel wait`, `notice wait`, `surface ask`, `surface wait`, `interview`, `events watch`, `browser watch`, `docs review`, `fleet lease`, `fleet reserve --wait`. |
| `125` | Target not found (unknown, exited, reaped, or the daemon restarted). | `op get`/`wait`/`cancel`, `term read`/`wait`/`watch`, `desktop`, `backlog`, window verbs (`editor`, `viewer`, `panel`, `chat`, `overlay`, `dock`, `window`, `screenshot`), `browser`, `http`. |
| `130` | Operation ended because it was cancelled. | `op wait`, `op start --wait`. |

Commands that run a child process mirror its exit code: `op wait` and `op start --wait` return the operation's exit code (`0`–`255`); `secret run` and `fleet lease ... -- cmd` return `<cmd>`'s exit code (`fleet lease` returns `127` when `<cmd>` cannot start); `http --send` returns `curl`'s exit code when non-zero.

`ask` (and `program-ask`) use the Program Question Protocol's own codes: `0` answered, `1` dismissed, `2` expired, `3` withdrawn or the asker is gone, `4` `--timeout` ran out, `64` usage error or refused, `69` protocol not available here. `edit` exits `64` on a usage error and `69` when the protocol is not available and it cannot fall back (without `--wait`, or for a diff).
