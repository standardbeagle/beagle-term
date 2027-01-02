---
title: bctl commands
description: Look up every bctl command for terminals, operations, desktops, messages, secrets, the web host, and fleet (beta), with --host and exit codes, grouped by task.
head:
  - tag: title
    content: bctl commands - reference and exit codes | BeagleTerm
---

`bctl` (pronounced *beagle control* or *B control*) is the command-line client for BeagleTerm's session server and the BeagleTerm window. You'll use it from a shell, a script, or a coding agent to inspect terminals, run commands that outlive the BeagleTerm window, control panels, or reach WSL and SSH hosts. It was called `beaglectl` before, and that name still runs `bctl`.

Start with three read-only commands to confirm `bctl` can reach your session server:

```bash
bctl capabilities       # what this bctl, the session server and the window support
bctl term list          # live terminals and their state
bctl op list --running  # running operations
```

Copy a terminal ID from `bctl term list` to read its screen with `bctl term read <id>`. If `bctl op list --running` is empty, try starting a short operation and checking its result. Replace `<id>` with the ID the first command prints; the output shows the state, exit code, and last lines:

```bash
bctl op start -- git --version
bctl op get <id>
```

If `bctl` can't find the session server, run `bctl paths` to see where it's looking. `bctl help` prints every command, and most verbs also take `--help` (see [`help`](#help) for the exceptions).

What works depends on whether the BeagleTerm window is open:

- **With the BeagleTerm window closed**, commands that talk to the session server still work, including listing terminals, running operations, and reaching WSL and SSH hosts with [`--host`](#targeting-another-host---host).
- **With the BeagleTerm window open**, you can also run commands that act on the window, such as opening an editor or browser panel. `bctl capabilities` reports whether a BeagleTerm window is reachable.

The **session server** is the background process that owns your live work so it survives closing the BeagleTerm window; variable names call it the daemon. A **terminal** is a live shell or program running in the session server. An **operation** is a command started with `op start` so it keeps going if your shell or the BeagleTerm window closes.

In the syntax lines below, `<value>` is a placeholder you replace, `[...]` is optional, and `...` means you can repeat the argument.

| Area | Commands |
| --- | --- |
| [Terminals](#terminals) | `term`, `tmux`, `tag`, `top`, `procs`, `shells`, `port` |
| [Operations and checks](#operations-and-checks) | `op`, `templates`, `check`, `addon`, `serve`; in the next beta: `service`, `containers` |
| [Desktops and window](#desktops-dock-and-window-overlays) | `desktop`, `dock`, `open`, `browser`, `editor`, `viewer`, `panel`, `chat`, `overlay`, `window`, `screenshot`, `edit`, `docs`, `http`, `action` |
| [Activity and resume](#activity-hooks-and-resume) | `activity`, `hooks`, `resume` |
| [Messages and questions](#messaging-questions-notices-surfaces-and-widgets) | `msg`, `ask`, `notice`, `interview`, `surface`, `widget` |
| [Agents and MCP](#agents-plugin-skills-and-mcp) | `mcp`, `plugin`, `agents`, `skill`, `agent-here`, `claude`, `accounts` |
| [Web host](#web-host) | `web` |
| [Fleet and backlog (beta)](#fleet-provenance-and-backlog) | `fleet`, `provenance`, `backlog`, `machines` |
| [Secrets](#secrets) | `secret` |
| [Session and diagnostics](#session-diagnostics-and-utility-commands) | `exec`, `var`, `list`, `status`, `send`, `report`, `feedback`, `project` (beta), `events`, `formats`, `shutdown`, `paths`, `capabilities`, `version`, `help`; in the next beta: `branches`, `worktree` |
| [Remote hosts](#targeting-another-host---host) | `--host`, `BEAGLE_HOST` |
| [Exit codes](#bctl-exit-codes) | `0`–`4`, `64`, `69`, `75`, `122` (in the next beta), `124`, `125`, `127`, `130`, child exit codes |

## Where it is installed and how it finds the server

| Installation | Where `bctl` is |
| --- | --- |
| Windows installer (Setup.exe) | `%LOCALAPPDATA%\BeagleTerm\current`, beside `BeagleTerm.exe` (added to `PATH`) |
| Windows portable zip | Inside the extracted folder |
| Linux one-line installer | `~/.local/bin/bctl` |
| Linux release archive (manual install) | `~/.local/opt/BeagleTerm` if you follow the manual install steps |
| WSL or SSH host | Inside the deployed session-server payload |
| Source build | `tman publish-win` and `scripts/build.sh` build `bctl` and place it beside the app and the session server (`tman` is the project's task runner). For plain `dotnet run` or `dotnet build`, run `go build` in `tools/bctl` |

You can also [install bctl on its own](../../install/#bctl-on-its-own).

To locate the session server, `bctl` checks these endpoints in order:

1. `BEAGLE_DAEMON_SOCKET`, using `BEAGLE_DAEMON_KEY` or `<socket>.key` beside it.
2. `local-server.info`.
3. The `session-server` socket in the runtime directory.

The runtime directory depends on which environment variables or settings are present:

| Condition | Runtime directory |
| --- | --- |
| `BEAGLE_RUNTIME_DIR` or `runtime` in `paths.conf` is set | That directory; a named instance lives in `<root>/<name>` |
| `XDG_RUNTIME_DIR` is set | `$XDG_RUNTIME_DIR/beagle-term<suffix>` |
| Otherwise | `<temp>/beagle-term-<UID\|user><suffix>` |

`<suffix>` is `-<name>` when `BEAGLETERM_INSTANCE=<name>` is set, and empty otherwise.

Commands that talk directly to the BeagleTerm window use two separate endpoints:

- **Window control socket:** reads `BEAGLE_CONTROL_SOCKET` and `BEAGLE_CONTROL_KEY` (exported into BeagleTerm terminals), or else `control.json` in the state directory that `bctl paths` prints. It serves `exec`, `var`, `list`, `status`, `widget <id>`, `report`, `feedback`, `send`, `term split` without `--template`, and `term rename` as a fallback.
- **Program Question / Edit endpoint:** reads `PROGRAM_QUESTION_SOCKET` and `PROGRAM_QUESTION_TOKEN` for `ask` and `edit`. This is BeagleTerm's terminal-to-window channel for interactive prompts and file edits.

Two shared flags work across multiple verbs, though not every command accepts them:

| Flag | Accepted by | Effect |
| --- | --- | --- |
| `--pretty` | `term`, `op`, `check`, `templates`, `desktop`, `activity`, `browser`, `http`, `action`, `serve`, `shells`, the [overlay commands](#desktops-dock-and-window-overlays), and the window-control commands `exec`, `var`, `list`, `status`, `widget <id>`, and `send` | Pretty-print JSON output. |
| `--session <id>` | `exec`, `var`, `status`, and `widget <id>` only | Target a GUI session ID (one of the BeagleTerm window's PowerShell sessions from `bctl list`). |

Special invocation names and shorthands:

- In BeagleTerm's own interactive shell, `bc` is short for `bctl` on a host that has no `bc` program of its own (usually Windows). Where the POSIX calculator is installed, as on most Linux hosts, `bc` stays the calculator. Scripts never see the short name, so always write `bctl` in them.
- `bctl <url>` opens `<url>` through `open` (Linux terminals set `BROWSER=bctl`).
- Running the binary as `tmux` (from `tmux-shim/`) invokes the built-in `tmux` personality.
- Running the binary as `program-ask` invokes `ask`.
- Running the binary as an askpass helper under `secret run --askpass` answers `ssh`, `sudo -A`, or `git` prompts.

See [Environment variables](../environment/) for the full list of variables.

## Targeting another host (`--host`)

`--host` runs a command against a WSL distro or SSH machine from your current terminal, without opening a remote shell first.

These commands accept `--host`:

- **Terminals and desktops:** `term`, `desktop`, `activity`, `tag`, `top`, `procs`, `shells`, `status set|clear|list`.
- **Operations and projects:** `op`, `check`, `project`, `backlog`, `templates`, `addon`, `serve`, and in the next beta `containers`, `branches`, and `service list` (the other `service` verbs must run on that host).
- **Messages and displays:** `msg`, `notice`, `surface`, `interview`, `widget publish|remove|list` (and `widget pick` in the next beta), `docs`, `http`.
- **Server and accounts:** `events`, `shutdown`, `capabilities`, `accounts`, `machines`, `secret list|has`.
- **Window commands:** the [overlay commands](#desktops-dock-and-window-overlays), `action list|run|get|remove`, and `browser watch`, in addition to `desktop`, `docs`, and `http` above.

Exceptions:

- `fleet` and `provenance` don't take `--host`: both connect to this terminal's own session server (`provenance` takes the host to search as its first argument).
- `secret run`, `set`, `import`, `restore`, `backup-status`, `backup-hook`, and `secret delivery` (in the next beta) refuse `--host`; they work on this host only.
- `term split` without `--template` acts on the BeagleTerm window.
- `activity status` writes an escape sequence to the terminal and doesn't connect to a session server.
- `open`, `edit`, and every `browser` verb except `watch` don't take `--host`. `open` and `browser` go through this host's session server; `edit` uses `PROGRAM_QUESTION_SOCKET`.
- `mcp` takes no `--host`; its tools take a `host` argument instead.

```bash
bctl term list --host wsl://Ubuntu
bctl op start --host ssh://dev@build-box:2222 --cwd /srv/app -- make test
```

Accepted URI forms are `wsl://[Distro]`, `ssh://[user@]host[:port]`, and `workspace://[user@]host[:port]`. `BEAGLE_HOST` sets the default when you omit `--host`. Remote hosts are reached through the deployed session server's `--attach` relay over `wsl.exe` or `ssh`.

## Terminals

### `term`

Inspect and drive terminals owned by the session server. Every subcommand works with the BeagleTerm window closed except `term split` without `--template`, which shows a split in the BeagleTerm window.

| Command | Effect |
| --- | --- |
| `bctl term list [--needs-input]` | List live terminals on the session server and their state (JSON). |
| `bctl term read <id> [--json]` | Print the visible terminal screen as plain text (or JSON). |
| `bctl term send <id> [--enter] [--force <clientId>\|user] [--] <text>` | Type text into a terminal. `--enter` appends Enter; after `--`, every argument is literal text. If another client holds the terminal it refuses; `--force user` asks the user in the BeagleTerm window, who can still deny it. |
| `bctl term key <id> <key>... [--force <clientId>\|user]` | Press named keys (`enter`, `esc`, `tab`, `space`, `backspace`, `delete`, `up`, `down`, `left`, `right`, `home`, `end`, `pgup`, `pgdn`, `ctrl-<letter>`). |
| `bctl term wait <id> --until <needs-input\|working\|idle\|exited> [--timeout <s>] [--after-change]` | Block until the terminal reaches a state (`--after-change` waits for a state transition first). |
| `bctl term watch <id> [--json] [--styles] [--count N] [--timeout <s>]` | Stream a terminal's screen as a snapshot followed by deltas, state changes, and exit. |
| `bctl term kill <id> [--force <clientId>\|user]` | End a terminal (`--force user` asks the user in the BeagleTerm window). |
| `bctl term create --readonly --from-stdin [--title T] [--desktop D] [--cols N] [--rows N] [--close-on-eof \| --keep]` | Open a read-only terminal streaming `stdin`; prints its ID. |
| `bctl term rename <id> <name...>` | Name a terminal on its session server. The name appears in tabs, on your phone, and in the [Inbox](../../inbox/), the beta column where notices and agent questions collect. |
| `bctl term split [<id>] [--off]` | Show a terminal beside the foreground one in the BeagleTerm window (`--off` closes the split). |
| `bctl term split --template <name> [--name <title>] [--cwd <dir>] [--down] "<task>"` | Start an agent template in a new pane beside this terminal. An agent template is a named coding-agent command configured on the host; [`bctl templates`](#templates) lists them. |

Stream a command's output into a read-only terminal with `term create`:

```bash
make test 2>&1 | bctl term create --readonly --from-stdin --title "tests"
```

### `tmux`

`bctl tmux <tmux command>` runs BeagleTerm's built-in tmux commands against the session server's panes. Terminals BeagleTerm starts have `TMUX` and `TMUX_PANE` set and find the `tmux` shim first on `PATH`, so you can run `tmux` directly.

| Task | Commands |
| --- | --- |
| Create panes and sessions | `split-window`, `new-window`, `new-session -d` |
| Inspect | `capture-pane`, `list-panes`, `list-windows`, `list-sessions`, `display-message -p`, `show-options`, `has-session` |
| Arrange panes | `select-layout`, `select-pane`, `resize-pane`, `swap-pane`, `break-pane`, `join-pane`, `move-pane` |
| Control panes and windows | `send-keys`, `rename-window`, `respawn-pane`, `kill-pane`, `wait-for` |
| Message other processes | `send-message`, `read-messages` (BeagleTerm extensions) |

Bare `tmux`, attached `new-session`, `attach`, and `-L`/`-S` for another server pass through to real `tmux` when it is installed.

### `tag`

`bctl tag <process-id|%N|self> [tag ...] [--remove <tag>]... [--clear] [--host H] [--json]` adds, removes, or clears labels on a terminal (for example `team:x role:y`) so event selectors like `--select tag:...` can match it. `%N` is a tmux-style pane address.

### `top`

`bctl top [--once] [--json] [--interval <s>] [--host H]` lists every terminal on the session server with CPU, memory, project, git branch, and listening ports. It opens as a table beside this terminal and refreshes every `--interval` seconds, defaulting to `2` with a range of `0.5`–`60`, or prints one snapshot with `--once`. CPU and memory show only when `bctl` runs on the session server's host (Linux or WSL).

### `procs`

Inspect or clean up leftover processes from ended terminals.

| Command | Effect |
| --- | --- |
| `bctl procs leftover [--json]` | List leftover processes from ended terminals. |
| `bctl procs leftover --reap [--pid N]... [--json]` | End all leftover processes, or only the named PIDs. |
| `bctl procs mode [off\|report\|auto] [--json]` | Show or set how the session server handles leftovers (default `auto`). |

### `shells`

`bctl shells [--json] [--host <uri>]` (alias: `shell`) lists the Windows shells a WSL host can open.

### `port`

`bctl port forward <port> [--json]` forwards this host's `localhost:<port>` to the same port on the computer running the BeagleTerm window while the command stays open.

## Operations and checks

### `op`

Run and track commands in the session server that outlive the calling process and the BeagleTerm window. In the current release, if an update restarts the session server while an operation is running, the server runs that operation again from the beginning. Pass `--once` for anything that must not run twice, such as a deploy or a push, because an interrupted command may have already done part of its work. For example: `bctl op start --once -- ./deploy.sh`.

| Command | Effect |
| --- | --- |
| `bctl op start [--host <uri>] [--cwd <dir>] [--report-to <id\|self>] [--end-with-parent] [--once] [--service] [--tag <t>]... [--secret <name>]... [--wait [--timeout <s>]] -- <cmd> [args]` | Start a command in the session server and print its operation ID. |
| `bctl op start --template <name> [--name <title>] [--cwd <dir>] [--host <uri>] "<task>"` | Start a host agent template with `<task>` passed as one argument. |
| `bctl op list [--running]` | List operations known to the session server. |
| `bctl op get <id>` | Read an operation's state, exit code, and output tail. |
| `bctl op wait <id> [--timeout <s>]` | Block until an operation finishes and mirror its exit code. |
| `bctl op cancel <id> [--force <clientId>\|user]` | Stop a running operation. |
| `bctl op repaired <id>` | *(In the next beta)* Remove the output kept of an operation that failed. |

Key flags for `op start`:

- `--wait` waits for the command to finish and mirrors its exit code.
- `--end-with-parent` stops the operation when the terminal that started it ends.
- `--once` keeps a session-server update from running the command again.
- `--service` (alias `--long-lived`) marks work that's meant to keep running, like a dev server.
- `--secret <name>` sets a stored secret in the command's environment.

If the session server no longer knows an operation, such as after a crash, `op get`, `op wait`, and `op cancel` exit `125`. `bctl wait` has been removed and exits `1`; use `bctl op wait <operation-id>` instead.

In the next beta, interrupted operations don't restart by default:

- If the session server stops or an update restarts it while an operation runs, the operation ends in state `cut-off`, and `op wait` exits `122` and prints how to start it again.
- While it isn't clear yet whether an operation will run again, its state is `pending`.
- Each operation gets its own temporary folder, which is removed when it ends. `op start --keep <file>` names files to keep with its result, and `--remove <path>` names what it writes elsewhere and nobody needs. After a failure, its logs, test reports, and crash files are kept too, and `op get` shows where.
- `op list --unrepaired` lists the failed operations whose output is still kept.
- Pass `--rerun` when you want the session server to run a cut-off operation again from the start (`--once` wins over `--rerun`). Use `--rerun` only for work meant to keep running or safe to run twice.
- Even with `--rerun`, command lines that push, publish, deploy, or merge never repeat. BeagleTerm recognizes them by their text (`git push`, `npm publish`, `kubectl apply`, `./deploy.sh`), though it can't see what a script with another name does.
- `--service --restart <rule> --name <n>` also declares a managed [`service`](#service).

### `templates`

`bctl templates [--json] [--host <uri>]` (alias: `template`) lists each agent template configured on the host with its name, description, and command.

### `check`

Read or report structured build, test, and lint results tracked by the session server.

| Command | Effect |
| --- | --- |
| `bctl check list` | List build, test, and lint results the session server recognized. |
| `bctl check get <check-id>` | Read one result: counts, `file:line` diagnostics, and failed tests. |
| `bctl check report` | Report a run the session server couldn't see. |

Run `bctl check --help` for flags.

### `addon`

Manage programs that start automatically with the session server (alias: `addons`).

| Command | Effect |
| --- | --- |
| `bctl addon list [--all] [--json]` | List registered addons. |
| `bctl addon add <name> [...] -- <cmd>` | Register a program to start with the session server. |
| `bctl addon enable\|disable\|restart\|remove <name>` | Turn an addon on or off at server start, restart a running one, or unregister it. |

### `serve`

`bctl serve [list] [<path>] [--json]` lists what a folder can be served with. `bctl serve run <entry> [<path>] [--no-wait] [--timeout <s>]` starts one of those servers and prints its URL.

### `service`

In the next beta, manage long-running programs kept up by a restart rule (alias: `services`).

| Command | Effect |
| --- | --- |
| `bctl service list` | List managed services. |
| `bctl service add <name> [--restart always\|on-failure\|never] ... -- <cmd>` | Register a service with its restart rule. |
| `bctl service start\|stop\|restart\|remove <name>` | Start, stop, or restart a managed service, or delete its definition. |
| `bctl service attach <name> [terminal]` | Tell BeagleTerm which terminal a service runs in now, for a service that something else restarts (`--outside`). Defaults to this terminal. |

### `containers`

In the next beta, `bctl containers` (alias: `container`) manages containers the session server stops when they sit idle. Run `bctl containers [list]`, `start <name>`, `stop-idle`, or `setting [off|report|auto] [--limit N]` (default `report`).

## Desktops, dock, and window overlays

A **desktop** is a tab in the BeagleTerm window that holds a group of terminals. The **dock** is the strip where you park terminals you aren't watching full-size. An **overlay** is a panel shown over or beside a desktop, such as an editor, file viewer, widget panel, browser panel, or agent chat.

Except for `edit` (which uses `PROGRAM_QUESTION_SOCKET`), the commands in this section route through the host's session server to the BeagleTerm window holding your terminal, so they work from WSL and SSH terminals too. The **overlay commands** (`editor`, `viewer`, `panel`, `chat`, `overlay`, `dock`, `window`, `screenshot`) all accept `--timeout <s>` and `--host`. Their `open`, `list`, `dock move`, and `screenshot` verbs also accept `--desktop <id|name>`.

### `desktop`

Manage desktops and where terminals sit in panes or the dock, on this host or on other hosts through the BeagleTerm window.

| Command | Effect |
| --- | --- |
| `bctl desktop list` | List this host's desktops and those the BeagleTerm window reports from other hosts. |
| `bctl desktop new <name...>` | Create a new desktop on this host (appears as a tab in open windows). |
| `bctl desktop rename <desktop> <name...>` | Change a desktop's tab name. |
| `bctl desktop close <desktop>` | Detach a desktop tab; its terminals keep running. |
| `bctl desktop attach <desktop>` | Show a detached desktop as a tab again. |
| `bctl desktop shutdown <desktop>` | Stop everything running in a desktop and remove it (this host's desktops only). |
| `bctl desktop move <process> <desktop>` | Move a terminal to another desktop (across hosts via the BeagleTerm window). |
| `bctl desktop dock <process> [--size N] [--column C]` | Move a terminal into the dock (`--column`: ID, 1-based position, or `preview` / `compact`). |
| `bctl desktop undock <process>` | Move a docked terminal back to a pane. |
| `bctl desktop pin <process> [--off] [--size N]` | Pin or unpin a terminal's size on desktop resize. |
| `bctl desktop focus [--process] <desktop\|process>` | Bring a desktop or terminal forward; switches tab only if the BeagleTerm window has focus (`--process` reads the argument as a terminal). |
| `bctl desktop split <process> [--beside <process>] [--down] [--off]` | Show a terminal beside or below another in the BeagleTerm window, or close the split. |
| `bctl desktop layouts [--path DIR]` | List the desktop layouts a repository ships and what each would start. |
| `bctl desktop save <desktop> [--name L] [--path DIR] [--replace]` | Save a desktop's layout to `.beagleterm/<name>.layout.kdl` in its repository. |
| `bctl desktop open <layout> [--path DIR] [--another]` | Make a desktop from a layout you trust; one already open is shown instead. Its commands wait for Start. |

### `dock`

`bctl dock list|show|hide` lists dock columns and docked terminals or toggles the dock strip. `bctl dock move <process> <column>` moves a terminal to a column (`preview` or `compact`).

### `open`

`bctl open [--panel [--new]|--system] [--json] <url>` opens a URL on the machine running the BeagleTerm window, following **Settings > General > Open web pages in** unless overridden. `--panel` opens a BeagleTerm browser panel (reusing one on the same origin unless `--new`) and prints JSON; `--system` uses the system browser. Localhost ports on a remote host are forwarded first.

### `browser`

`bctl browser <verb> [value] [--panel <id>]` automates or inspects BeagleTerm browser panels in the BeagleTerm window from any host.

| Verb | Value or usage |
| --- | --- |
| `open`, `navigate` | Address to open or load. |
| `list`, `info`, `close` | List panels, inspect one, or close it. |
| `present` | Placement: `modal`, `tile`, `dock`, or `front`. |
| `snapshot`, `text`, `html`, `console`, `network` | Inspect element refs, text, HTML, console output, or network activity. |
| `click` | Element ref from `snapshot`, or `--selector` with a CSS selector. |
| `type` | Text to type; `--ref` or `--selector` names the field, and `--submit` sends it. |
| `select` | Option value to choose; `--ref` or `--selector` names the list. |
| `press` | Key name (`Enter`, `Tab`, `Escape`). |
| `eval` | JavaScript expression to evaluate. |
| `scroll`, `back`, `forward`, `reload` | Scroll or navigate history and reload. |
| `wait_for` | Wait using `--selector` or `--text` (and optional `--timeoutMs`), with no bare value. |
| `watch` | `bctl browser watch [--panel id] [--json] [--types console,errors,network,nav] [--bodies] [--count N] [--timeout s]` streams panel events. |

### `editor`

`bctl editor open|list|read|write|save|close [<path|id>] [--line N] [--column N] [--desktop D]` manages file editor overlays on this host's files. Relative paths resolve against your working directory. `write` replaces the buffer from `--text` or `stdin` without saving, and `close` refuses unsaved buffers.

### `viewer`

`bctl viewer open|list|close [<path|id>]` displays images, PDFs, markdown, and other files in a viewer overlay on this host. Add `--panel` to `open` to show the file as a pane beside the terminal.

### `panel`

`bctl panel kinds|open|list|read|refresh|close [<kind|id>] [--repo dir] [--process id]` lists built-in widget panel kinds (such as git status, log, and branches) and opens, reads, refreshes, or closes them.

### `chat`

`bctl chat open|list|close [<acp|claude|id>] [--agent <name|cmd>] [--permission ask|accept-edits|allow-all] [--cwd DIR] [--process ID]` manages coding-agent chat overlays in the BeagleTerm window. `acp` is the Agent Client Protocol; its named agents are `opencode` by default, `copilot`, `agy` (Antigravity), `codex`, `cursor`, or a command line. For GitHub Copilot, run `bctl chat open acp --agent copilot`.

### `overlay`

`bctl overlay list|focus [<id>]` lists open editors, viewers, panels, chats, browser panels, and the dock, and brings an overlay forward by ID.

### `window`

`bctl window screenshot [--out file.png] [--max-width N] [--desktop D]` captures a PNG of the BeagleTerm window only, leaving the rest of your display out. It defaults to `./beagleterm-<time>.png` at 1600 px max width and shows a toast naming who took it.

### `screenshot`

`bctl screenshot [--out file.png] [--max-width N] [--desktop D]` is shorthand for [`bctl window screenshot`](#window).

### `edit`

`bctl edit [--wait] [+LINE] <file>...` opens files in the BeagleTerm window through the Program Question Protocol. Without `--wait` it returns at once; with `--wait` (or `-w`) it waits until the user closes each file, so `EDITOR="bctl edit --wait"` works with `git`, `crontab`, and agents. In a terminal without the protocol, `--wait` runs `$PROGRAM_EDIT_EDITOR` or `vi` instead. `bctl edit --git REV|--against PATH <file>` offers a diff against a Git revision or another file, for one file at a time without `--wait`.

### `docs`

`bctl docs [list [--json] | view <file|dir> | review <file> [--wait <s>] [--no-write]]` opens plans and developer docs beside the terminal. Review actions (**Approve** / **Request changes**) write back to the document unless `--no-write` is given. `--wait` accepts `1`–`600` seconds and exits `0` when approved, `3` when changes are requested, `2` when dismissed, or `124` on timeout.

### `http`

`bctl http [--send [--json] [--open]] [--desktop D] [--env NAME] [--host URI] [--] <curl args>` opens the HTTP request panel without sending. You can also paste full commands with `bctl http curl <pasted command>` or `bctl http wget <pasted command>`. `--send` runs the request from this host, and `--send --json` prints the response without opening the panel unless `--open` is also given.

### `action`

Register commands in the BeagleTerm window's menus and command palette, or trigger registered actions from scripts.

| Command | Effect |
| --- | --- |
| `bctl action register <id> --title T [--description D] --target palette\|folder\|project\|worktree\|host [--when any\|repo\|worktree] [--install] -- <argv>` | Add a command to the BeagleTerm window's menus or command palette. |
| `bctl action list [--target T] [--path P] [--json]` | List registered actions, optionally filtered by target or path. |
| `bctl action run <id> [--path P] [--wait] [--json]` | Run a registered action by ID (`--wait` blocks until it finishes). |
| `bctl action get <runId> [--wait] [--json]` | Read the status or result of an action run. |
| `bctl action remove <id>` | Unregister an action from the menus and command palette. |
| `bctl action result [--toast TEXT] [--tone ...] [--open-terminal --cwd DIR [--title T] [--placement tile\|desktop] [-- argv]]` | Return a toast or open a terminal as an action's result. |

## Activity, hooks, and resume

### `activity`

Report or query terminal state, progress, notifications, and clickable dock badges.

| Command | Effect |
| --- | --- |
| `bctl activity list [--needs-input]` | List every live process on the session server and its state. |
| `bctl activity status <idle\|working\|done\|blocked\|error\|clear> [--msg T] [--progress N] [--id ID] [--kind permission\|question\|auth] [--app A] [--title T] [--print]` | Tell BeagleTerm whether your program is working, waiting, or done by writing an OSC 7501 escape sequence that BeagleTerm reads from terminal output, with no session-server connection needed. `--print` writes it to `stdout`; `activity status --query --print` prints the feature-detection query. |
| `bctl activity report [--state <needs-input\|working\|idle>] [--evidence T] [--status T] [--progress <0-100\|clear\|indeterminate>] [--notify T [--notify-title T]] [--process ID]` | Report activity from an agent hook (defaults to `BEAGLE_PROCESS_ID`). Supply at least one of `--state`, `--status`, `--progress`, `--notify`, a badge flag, or a clear flag. |
| `bctl activity report --badge k=v [--badge-action k=<id>] [--clear-badge k \| --clear-badges]` | Set or clear up to 4 clickable status badges on your terminal's dock card and desktop row. |
| `bctl activity hook <event>` | Claude Code lifecycle hook entry point (`session-start`, `session-end`, `user-prompt-submit`, `pre-tool-use`, `post-tool-use`, `post-tool-use-failure`, `permission-request`, `notification`, `subagent-start`, `subagent-stop`, `stop`, `stop-failure`, `interrupt`). For `permission-request` on a Bash command it also answers Claude when command approval is on for the host (Settings > General): allowed, or refused with what to do instead. Otherwise Claude asks you as usual. |

### `hooks`

Print or install hook configuration so supported agent CLIs report their activity state to BeagleTerm automatically.

| Command | Effect |
| --- | --- |
| `bctl hooks print <claude\|codex\|gemini>` | Print hook configuration so that CLI reports `working`, `needs-input`, and `idle` to BeagleTerm. |
| `bctl hooks install <claude\|codex\|gemini> [--dry-run] [--project]` | Merge the hook configuration into that CLI's settings, keeping existing config and saving a backup. `--project` installs into the current repository and works for `claude` and `gemini` only; `codex` has no per-project config and refuses it. |

### `resume`

Tell the session server how to restart an interactive program after a session-server restart.

| Command | Effect |
| --- | --- |
| `bctl resume set [--pid N] [--cwd DIR] [--strict] -- PROGRAM [ARGS...]` | Emit an OSC 7577 escape sequence so the session server knows how to restart the program after a server restart. |
| `bctl resume clear [--pid N] [--strict]` | Withdraw a previously registered resume command. |
| `bctl resume claude-hook [--debug]` | Claude Code `SessionStart` hook that records `claude ... --resume <session>`. |

### `conversations`

In the next beta, `bctl conversations [--json] [--host H]` lists every agent conversation that an open terminal or chat of the host shows or can resume, whether or not the agent runs (alias: `conversation`). Each has its agent, id, terminal or chat, desktop and state: `running`, `process-gone`, or `ended-by-user` in a terminal that is still open. `--json` also has the ids a conversation had before, such as before `/clear`.

The command exits with 1 and says why when the list can't be complete, and still prints what it found. Panels that run on another computer are listed apart, under `unseen`. Treat a conversation as closed only when the list is complete and it can't be one of the unseen.

## Messaging, questions, notices, surfaces, and widgets

### `msg`

Send messages between processes on this host or on other hosts connected to the BeagleTerm window. Messages go to a **mailbox** (messages an agent reads when it's ready) by default, or you can type them into a terminal with `--typed`. Identity comes from `BEAGLE_PROCESS_TOKEN`.

| Command | Effect |
| --- | --- |
| `bctl msg list [--json]` | List every messageable process on this session server (address, window, state, unread count). |
| `bctl msg send <to> <text...> [--typed] [--interrupt] [--no-enter] [--when-ready] [--now] [--timeout <d>] [--thread <t>] [--no-ping] [--force <clientId>\|user] [--json]` | Send a message (`-` reads `stdin`). `<to>` is a pane `%N`, a tmux-style window `@N`, `*`, `processId`, unique name, or `host/target`. Default mode is `mailbox`, and `--typed` types into an idle terminal. `--when-ready` queues typed delivery until the target is ready; `--now` refuses instead of queuing when a remote host in `host/target` is away. |
| `bctl msg reply <messageId> <text...> [--typed]` | Reply to a message's sender in its thread (including across hosts). |
| `bctl msg peers [--agents] [--json]` | List every process on every host the BeagleTerm window reaches. |
| `bctl msg deliver --to <x> [--from-label <tool>] [--thread <t>] [--json] -- <text...>` | Put one message into an agent terminal's mailbox (never typed); `<x>` accepts a `processId`, OS PID, name, `self`, or `host/target`. |
| `bctl msg status <messageId...> [--json]` | Check whether sent messages are `queued`, `read`, `delivered` (a user's answer shown in a turn still running), `dropped`, or `unknown`. Messages to another host report `delivered`, `refused`, `expired` after 90 days, or `uncertain` instead. |
| `bctl msg hook <event>` | Agent plugin Claude Code hook (`session-start`, `user-prompt-submit`, `post-tool-use`, `stop`) that hands unread mail to the agent and acknowledges it. |
| `bctl msg recv [--wait <s>] [--max <n>] [--peek] [--json]` | Read messages from your mailbox and remove them unless `--peek` is given. |
| `bctl msg peek [--max <n>] [--json]` | Read mailbox messages without removing them. |
| `bctl msg ack <messageId...> \| --all` | Remove handled messages from your mailbox. |
| `bctl msg wait [--timeout <s>]` | Block until your mailbox has a message. |
| `bctl msg channel signal\|wait\|lock\|unlock <name> [--timeout <s>]` | Synchronize on `tmux wait-for`-style named channels. |

Send a message to pane `%3`'s mailbox:

```bash
bctl msg send %3 "build is green"
```

### `ask`

`bctl ask --title <q> [--option id=label[:detail]]... [--recommend id] [--choice ...] [--body TEXT | --body-file F] [--app A] [--multi|--text|--confirm] [--free-text] [--default V] [--expires D] [--key K] [--thread T] [--timeout <s>] [--json]` prompts the user for a choice, confirmation, or text reply in the BeagleTerm window through the Program Question Protocol and prints their answer (identical to `program-ask`).

### `notice`

`bctl notice post|list|withdraw|wait` posts status updates, answers, and action questions to a project's **notice queue**, a per-project list kept out of terminal scrollback, and to the [Inbox](../../inbox/) (beta). It also lists or withdraws them and waits for answers; run `bctl notice --help` for flags. In the next beta, if an agent exits while waiting for an answer, `bctl notice takeover <question-id>` asks the user to hand that pending question to you.

### `interview`

`bctl interview ask|wait|summary|done|close` runs a multi-round structured decision interview in a page beside the terminal and collects the user's answers. Run `bctl interview --help` for flags.

### `surface`

`bctl surface pin|post|ask|wait|close|list|archived` displays a **surface** (a markdown note, table, chart, form, list, progress bar, or sandboxed HTML frame shown beside the terminal) and collects button or form events. `list --archived` and `archived <archiveId>` show closed reviews; run `bctl surface --help` for flags.

### `widget`

Publish live data panels above your terminal or read widget data from the BeagleTerm window.

| Command | Effect |
| --- | --- |
| `bctl widget <id>` | Read widget data from the BeagleTerm window by widget ID. |
| `bctl widget publish <name> --json <doc\|-> \| --file <path>`<br>Also accepts `--prompt` (in the next beta) | Publish a live table, list, or chart above the terminal, replaced in place on republish. |
| `bctl widget remove <name>` | Remove a published widget from above the terminal (alias: `rm`). |
| `bctl widget list` | List published widgets (alias: `ls`). |
| `bctl widget pick <name>` | *(In the next beta)* Show a table with checkboxes and return the chosen rows. |

## Agents, plugin, skills, and MCP

### `mcp`

`bctl mcp` runs BeagleTerm's Model Context Protocol server over `stdin` and `stdout`. Your agent's MCP client launches it; if you run it by hand, it waits silently for protocol input. See [MCP tools](../mcp-tools/) for every tool it exposes.

### `plugin`

Install or export the bundled `beagleterm` Claude Code plugin on any host, including offline machines.

| Command | Effect |
| --- | --- |
| `bctl plugin install [--scope user\|project\|local] [--dir <path>] [--dry-run]` | Install the bundled `beagleterm` Claude Code plugin (all skills and `bctl mcp`) offline on any host. |
| `bctl plugin export [--dir <path>] [--dry-run]` | Write the bundled plugin marketplace files to a directory. |
| `bctl plugin path` | Print where the exported plugin goes. |
| `bctl plugin list` | List the files in the bundled plugin. |

### `agents`

Register, check, or remove `bctl mcp` and the bundled skills across your installed coding-agent CLIs. See [Agent plugin and MCP server](../../agents/plugin/) for each CLI's config file.

| Command | Effect |
| --- | --- |
| `bctl agents setup --agent <claude\|codex\|opencode\|gemini\|copilot\|qwen\|crush\|droid\|cursor-agent\|goose\|pi\|all>[,...] [--scope user\|project\|local] [--dir <path>] [--dry-run]` | Update the selected CLIs while keeping existing config and saving backups. `--scope local` applies to `claude` only; without `--agent`, it prints which CLIs are on `PATH`, writes nothing, and exits `1`. |
| `bctl agents status [--json]` | Show what is configured for each CLI. In a BeagleTerm terminal, some get the tools [with nothing configured](../../agents/plugin/#other-agents-in-a-terminal). |
| `bctl agents remove --agent <list> [--dry-run]` | Uninstall `bctl mcp` and skill entries from the selected CLIs. |

### `skill`

`bctl skill print` prints the standalone `bctl` skill file for Claude Code. `bctl skill install [--dry-run] [--project]` writes `~/.claude/skills/bctl/SKILL.md` (or `./.claude/skills/bctl/SKILL.md` with `--project`) after saving a backup.

### `agent-here`

Start a coding agent in a folder or a fresh Git worktree, or remove a worktree and its branch.

| Command | Effect |
| --- | --- |
| `bctl agent-here start [--path DIR]` | Start a coding agent in `--path`. |
| `bctl agent-here new [--path DIR] [--root DIR]` | Create a fresh Git worktree under `--root` and start an agent in it. |
| `bctl agent-here remove [--path DIR]` | Remove a worktree and its branch after asking. |

### `claude`

`bctl claude accounts [--json]` lists Claude account usage, `bctl claude profile <email> <profile> [--browser chrome|edge|brave]` maps an account to a browser profile, and `bctl claude card` opens the account-switch card.

### `accounts`

`bctl accounts [--json] [--host <uri>]` prints how much of its usage limits each configured AI account has left.

## Web host

### `web`

Manage the optional `beagle-web` add-on used for [Phone access](../../features/phone-access/). It binds `127.0.0.1` only (default port `5290`) and requires the ASP.NET Core runtime. Set `BEAGLE_WEB` if `beagle-web` isn't beside `bctl`.

| Command | Effect |
| --- | --- |
| `bctl web start [--port N] [--allow-host <name.ts.net:8443>]... [--at-login]` | Start `beagle-web` (`--at-login` also registers it to start at login with the same arguments). |
| `bctl web status [--json]` | Report whether `beagle-web` is `running`, `stale`, or `stopped`. |
| `bctl web stop` | Stop the local `beagle-web` process. |
| `bctl web autostart status [--json] \| off` | Show or remove the login autostart entry. |

## Fleet, provenance, and backlog

Fleet and backlog are in beta.

### `fleet`

Coordinate shared machines and `tman` build queues across a fleet. A **lease** reserves a whole shared machine, a **reservation** books cores, memory, or slots in a machine's queue, and both are **allocations**. Leases and reservations belong to the calling terminal and end when you release them or when that terminal exits; a lease also expires unless renewed.

| Command | Effect |
| --- | --- |
| `bctl fleet lease <name\|kind> [--reason r] [--wait 30m] [--hold 30m] [--json] [-- cmd args...]` | Wait for and hold a shared machine (or first free one of `<kind>`). With `-- cmd`, renews every 30s, sets `BEAGLE_FLEET_RESOURCE` and `BEAGLE_FLEET_LEASE`, and releases on exit. |
| `bctl fleet renew [lease-id] [--hold 30m]` | Extend one or all leases held by this terminal. |
| `bctl fleet release [lease-id \| --all]` | Release a lease. Without an ID it works only when this terminal holds one lease; with several it lists them and refuses. Use `--all` to end every lease held or queued by this terminal. |
| `bctl fleet status [--json]` | Show shared machines, current holders, and waiting queues. |
| `bctl fleet resources [list] [--json]` / `add <name> --kind <kind> [--capacity N]` / `remove <name>` | List, register, or remove fleet resources. |
| `bctl fleet top [--json] [--watch]` | Show each machine's `tman` queues and active allocations. |
| `bctl fleet stats [--days N] [--json]` | Show per-host daily build, test, and CI statistics (default 14 days). |
| `bctl fleet reserve --kind <kind> [--machine m] [--queue q] [--cores N] [--mem 2G] [--slots N] [--reason r] [--wait [--timeout 10m]] [--json]` | Book capacity in a machine's `tman` queue for this terminal. |
| `bctl fleet unreserve [allocation-id]` | End one or all reservations made by this terminal. |
| `bctl fleet cancel <allocation-id> [--machine m]` | Cancel an allocation owned by this terminal or its agent session. |
| `bctl fleet prio <allocation-id> <n> [--machine m] [--json]` / `prio --project <repo> <n>` | Move a waiting run up or down in priority (`-9` to `9`). |
| `bctl fleet overuse reply <incident> --action <killed\|finishing\|fixed-future\|restarting\|needs-user> [--note text]` | Reply to a BeagleTerm overuse alert for a run you started. |
| `bctl fleet hook pre-agent\|subagent-stop` | Plugin hooks for subagent fleet accounting (active only when `BEAGLE_FLEET_SUBAGENTS=1`). |

### `machines`

`bctl machines [--json] [--host <uri>]` lists machines that can run work right now, along with what's free, running, and queued.

### `provenance`

`bctl provenance <host> <pid|run-id> [--json]` traces the owning project, agent, pane, desktop, and host chain for a process or `tman` run. Use `.` as `<host>` for this machine.

### `backlog`

Queue `claude` or `agy` coding-agent sessions for a project on the host's session server.

| Command | Effect |
| --- | --- |
| `bctl backlog add [--project P] [--agent claude\|agy] [--title T] [--cwd DIR] [--priority urgent\|high\|normal\|low] [--desktop D] [--cores N] [--mem MB] [--source KIND:REF] [--url URL] [--json] (-- PROMPT... \| --prompt-file F \| stdin)` | Queue an agent session (up to 16,000 characters) and print its item ID. |
| `bctl backlog list [--project P] [--all] [--json]` | List queued and active items by project (`--all` includes finished items). |
| `bctl backlog remove <id>` | Remove an item from the queue (running agents keep running). |
| `bctl backlog move <id> (--before <id> \| --top \| --bottom)` | Reorder a queued item. |
| `bctl backlog plan [--project P] [--move ID (--before ID \| --top \| --bottom) [--priority P]] [--json]` | Show when each item is likely to start and end; with `--move`, show what that move would make earlier and later. It changes nothing. |
| `bctl backlog pause [--project P]` / `resume [--project P]` | Pause or resume starting queued items (globally or for one project). |
| `bctl backlog retry <id>` | Re-queue a failed or finished item. |
| `bctl backlog clear [--project P]` | Clear finished and failed items. |
| `bctl backlog source add <kind> [--project P] [--agent claude\|agy] [NAME=VALUE...]` / `list` / `remove <id>` | Import ready tasks from an external tracker (such as `worktrack`), list sources, or remove one. |

In the next beta, `backlog` adds model/branch controls and item-lifecycle verbs:

| Next-beta addition | Effect |
| --- | --- |
| `backlog add [--model M] [--effort E] [--branch B] [--proof KIND=WHEN,...] [--settles-branches]` | Set model, effort, branch, and proof options when queuing an item. |
| `backlog move <id> ... [--priority P] [--order T]` | Change priority or order while moving an item. |
| `backlog source add ... [--model M] [--effort E] [--rule TAG=AGENT[:MODEL[:EFFORT]]]` | Set default model, effort, and tag routing rules on a source; `source list` also shows the models each agent takes. |
| `bctl backlog source set <id> [--agent claude\|agy] [--model M] [--effort E] [--rule TAG=AGENT[:MODEL[:EFFORT]] \| --no-rules] [--ask-permissions]` | Change which agent, model, and rules later imports start with. |
| `backlog assign <id> [--agent claude\|agy\|any] [--model M] [--effort E] [--here]` | Assign or reassign an item's agent, model, or host. |
| `backlog limit <N>` / `show <id>` / `plan-now <id>` / `set-plan <id> [--revision N] [--file F]` | Set concurrency limit (`1`–`64`), inspect one item, trigger planning, or write a plan. |
| `backlog release-files <id> <path>...` | Release planned files a running item will not change, so items waiting for them can start; refused while a file has changes that are not on `main`. |
| `backlog start\|hold\|release\|reopen <id>` / `done <id> [--given-up]` / `stay-open <id> <minutes>` | Start, pause, release, or reopen an item; mark it done; or keep it open for a number of minutes. |
| `backlog plans [--project P] [--on\|--off] [--shared PATH=HOW ...] [--branch B]` | Configure project backlog planning options. |

## Secrets

### `secret`

Use and manage secrets stored in **Settings > Secrets**. There is no command that prints a secret value. From a terminal, `set`, `import`, `delivery` and `backup-hook set` wait until you approve them in the BeagleTerm window.

| Command | Effect |
| --- | --- |
| `bctl secret list [--json]` | List secrets held on this host: names, aliases, delivery, and expiry, never values (aliases: `ls`, `status`). |
| `bctl secret has <name>` | Exit `0` if held here by name or alias, `1` if not. |
| `bctl secret run [<name>...] [--allow-missing] -- <cmd> [args]` | Run `<cmd>` with the named secrets (or all held secrets) injected under each secret's name and aliases. |
| `bctl secret run --askpass <name> [--askpass-user <u>] -- <cmd> [args]` | Answer `<cmd>`'s `ssh`, `sudo -A`, or `git` password prompts using `<name>` without placing it in the environment. |
| `bctl secret set <name> [--from-env VAR] [--alias VAR]... [--description d] [--delivery auto\|on-request] [--hosts scope,...] [--replace]`<br>`--delivery auto-agents` (in the next beta) | Store a secret from an environment variable, `stdin`, or a non-echoing prompt, never a CLI argument. `--env VAR` is the old spelling of `--alias`. |
| `bctl secret import <VAR>... [--description d] [--hosts scope,...] [--replace]` | Import environment variables into the vault under their own names. |
| `bctl secret delivery auto\|auto-agents\|on-request <name>...` | *(In the next beta)* Change how stored secrets reach new terminals. |
| `bctl secret git-helper [--secret <name>] [--username <u>] get` | Act as a Git credential helper. |
| `bctl secret backup-status [--json]` | Show recovery key, backup folder, last verified backup, and any failure. |
| `bctl secret restore <file> [--keep newer\|local\|backup] [--key-from-env VAR] [--replace]` | Restore secrets from a `.btbackup` file. |
| `bctl secret backup-hook set <command> [--secret NAME]... [--timeout 5m]` / `show \| clear \| test \| log` | Configure or inspect a hook run after each verified backup (`BEAGLE_BACKUP_FILE`). |

Run a command with a stored secret in its environment:

```bash
bctl secret run NPM_TOKEN -- npm publish
```

## Session, diagnostics, and utility commands

### `exec`

`bctl exec <command>` runs a PowerShell command in the BeagleTerm window's session and prints JSON output (pass `--session <id>` from `bctl list` to pick another session).

### `var`

`bctl var <name>` prints a PowerShell variable's value from the BeagleTerm window's session.

### `list`

`bctl list [sessions|jobs]` lists active sessions or background jobs in the BeagleTerm window (`sessions` is the default).

### `status`

- `bctl status` prints the BeagleTerm window's terminal status (working directory, git state, and whether a command is running).
- `bctl status set <key> <text> [--title T] [--tone ok|warn|bad|info] [--click CMD] [--icon G] [--short T] [--long T] [--meter v[/max]] [--rich JSON|@file|-] [--json]` puts or replaces a status-bar item for this terminal (at most 8 per terminal).
- `bctl status clear <key>` removes this terminal's status-bar item, and `bctl status list [--json]` lists every status-bar item on the host.

### `send`

`bctl send <type> <json>` forwards a raw JSON message directly over the window control socket to the BeagleTerm window.

### `report`

`bctl report` opens the redacted [Problem report](../problem-report/) form in the BeagleTerm window.

### `feedback`

`bctl feedback [text...]` opens the **Send feedback** form in the BeagleTerm window pre-filled with `[text...]`, or prints a GitHub issue link when no window is reachable.

### `project`

Projects are in beta.

- `bctl project config [--repo <dir>] [--ask-again] [--json]` prints the repository's `.beagleterm/*.kdl` configuration as the host's session server reads it, including files, trust state, errors, and recognizers.
- `bctl project work [PROJECT] [--refresh] [--json]` lists open PRs, issues, and tasks.
- `bctl project attention [PROJECT [--refresh]] [--json]` shows what's waiting for the user.
- In the next beta: `project overview [--refresh]`, `project goals [PROJECT]`, and `project suggest-goal TITLE | --goal ID [--project P] [--piece ID]`.

### `worktree`

In the next beta, `bctl worktree show [PATH] [--json]` tells whom BeagleTerm made a worktree for, when it ends, and what still needs it. Without a path it takes the worktree you are in. A worktree BeagleTerm did not make has no record. Usage errors exit `2`.

### `branches`

In the next beta, `bctl branches` manages unmerged work for a project (beta). Run `bctl branches [list] [--project P] [--json]`, `merge <branch>`, or `drop <branch> --reason <why> [--tip <commit>]`; usage errors exit `2`.

Once work is merged and its item is over, the session server removes its worktree, its branch and the copy on the remote. `bctl branches cleanup [--all] [--json]` shows what goes next, what can't be told, and what was removed; `undo <id>` brings one back for 90 days; `setting [off|report|auto] [--limit N] [--keep-file PATTERN]...` shows or changes the rules. Changes are refused from a BeagleTerm terminal.

### `proof`

In the next beta, `bctl proof` handles what a finished backlog item shows for itself (beta). `bctl proof add <item> <kind> <file> --shows <line> [--commit <hash>]` hands in a `video`, `presentation`, `report` or `press-release`; `skip <item> <kind> --why <reason>` says why one is not there; `list [<item>] [--project P] [--json]` shows what was handed in, what is missing, and what the user said. `settings` shows what this host asks for, and `set [--project KEY] <kind>=<always|when-it-applies|never> ...` changes it for work that starts afterwards. A terminal hands in for its own item only.

### `events`

`bctl events watch|query|emit` streams, queries, or emits events on a host's session server for terminals, messages, operations, desktops, panes, and custom events. Run `bctl events --help` for flags.

### `formats`

`bctl formats [--json]` prints the locale, time zone, clock, and first day of the week from **Settings > General > Dates and times** (system default), so remote scripts can match local preferences instead of UTC. In JSON output, `source` is `window` when a BeagleTerm window is connected now, or `stale` when values come from the last connected window. It is `host` when no window has ever connected and the values come from this host.

### `shutdown`

`bctl shutdown status|announce|cancel` checks whether a host's session server is about to stop or be replaced and which terminals are still working (`announce` and `cancel` are reserved for the user and operator). Run `bctl shutdown --help` for flags.

### `paths`

`bctl paths` prints the settings file, instance, runtime (socket) and state directories, discovered session server, and the environment variables and settings-file keys that move each location.

### `capabilities`

`bctl capabilities [--json] [--host <uri>]` reports this `bctl`'s version, verbs, and MCP tools, plus the session server's version, instance, methods, and features. It also reports whether a BeagleTerm window is reachable and which features work on the target host.

### `version`

`bctl version` (alias: `--version`) prints the `bctl` build version you're running.

### `help`

`bctl help` (aliases: `--help`, `-h`) prints every command. Most verbs also take `--help`, such as `bctl check --help` or `bctl events --help`, with these exceptions:

- `op`, `term`, `desktop`, `activity`, `web`, and `screenshot` don't take `--help`.
- `hooks`, `skill`, `plugin`, `agents`, and `resume` print usage and exit `1`.
- `bctl report --help` ignores the flag and opens the problem-report form.
- `bctl feedback --help` treats `--help` as your feedback text.

## bctl exit codes

A command that runs another program passes on its exit code (`0`–`255`). `op wait` and `op start --wait` mirror the operation's code, `secret run` and `fleet lease ... -- cmd` mirror `<cmd>`'s code, and `http --send` returns `curl`'s non-zero code. Because a program can exit with one of `bctl`'s own codes such as `75`, `124`, or `125`, run `bctl op get <id>` to check whether an operation finished.

| Code | Meaning | Commands |
| --- | --- | --- |
| `0` | Success, target condition reached, secret held (`secret has`), or question answered (`ask`). | All commands. |
| `1` | General error, refusal, or invalid usage (`activity status` and next-beta `branches` exit `2` instead).<br>Secret not held on `secret has`, or conflicting secret aliases on `secret run`.<br>Failed delivery on `msg deliver`.<br>Question dismissed on `ask`, or edit failed on `edit --wait`. | Most commands, including `ask` and `edit`. |
| `2` | Missing named secret on `secret run` or next-beta `secret delivery`.<br>Unset environment variable on `secret set`, `secret import`, or `secret restore`.<br>Failing backups on `secret backup-status`, or failed hook on `secret backup-hook test`.<br>Invalid arguments on `activity status` or next-beta `branches`.<br>Dismissed by the user on `surface ask`, `interview`, or `docs review`; expired on `ask`. | `secret`, `activity status`, next-beta `branches`, `surface`, `interview`, `docs`, `ask`. |
| `3` | Secret already stored without `--replace`, or undecided restore conflicts.<br>Changes requested on `docs review`, or nothing withdrawn on `notice withdraw`.<br>Notice ended without an answer to you on `notice wait`: dismissed, withdrawn, replaced, expired, `poster-gone` when its terminal ended, or answered to another terminal.<br>Question withdrawn or asker gone on `ask`. | `secret set`, `secret import`, `secret restore`, `docs review`, `notice withdraw`, `notice wait`, `ask`. |
| `4` | User declined or didn't answer the window approval prompt on `secret`.<br>`--timeout` ran out on `ask`. | `secret set`, `secret import`, `secret restore`, next-beta `secret delivery`, `secret backup-hook set`, `ask`. |
| `64` | Usage error or refusal. | `ask` (`program-ask`), `edit`. |
| `69` | Program Question Protocol isn't available here. On `edit`, exits `69` when it can't fall back, such as without `--wait` or for a diff. | `ask` (`program-ask`), `edit`. |
| `75` | The session server was busy or full, so nothing was done; try again. For `op wait`, retry the wait, not `op start`. | Most session-server commands. |
| `122` | *(In the next beta)* The session server stopped while the operation ran, and it wasn't run again. | `op wait`, `op start --wait`. |
| `124` | Timed out before the condition was reached. | `op wait`, `op start --wait`, `term wait`, `term watch`, `msg recv --wait`, `msg wait`, `msg channel wait`, `notice wait`, `surface ask`, `surface wait`, `interview`, `events watch`, `browser watch`, `docs review`, `fleet lease`, `fleet reserve --wait`. |
| `125` | Target not found (unknown, exited, reaped, or the session server restarted). | `op get`/`wait`/`cancel`, `term read`/`send`/`key`/`kill`/`wait`/`watch`, `desktop`, `backlog`, `project work`/`attention`, the [overlay commands](#desktops-dock-and-window-overlays), `browser`, `http`. |
| `127` | The command couldn't be started. | `fleet lease ... -- cmd`. |
| `130` | Operation ended because it was canceled. | `op wait`, `op start --wait`. |
