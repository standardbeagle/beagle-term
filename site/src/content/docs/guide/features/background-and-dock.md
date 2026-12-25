---
title: Background tasks and the dock
description: A dock of live cards for long-running terminals, plus a CLI that starts work that outlives the window.
---

After this page you can park a terminal in the dock, read its state at a glance, and start a command that keeps running with the window closed.

## The dock

Backgrounded terminals appear as cards in the right rail. A card shows:

- A ring for the activity state: `disconnected`, `needs-input`, `stalled`, `working`, or `ready`, in that priority order.
- The program's own status line and a progress bar, when the program reports them.
- A live miniature of the terminal screen at its real proportions, coloured from the terminal's styled output. It appears on the expanded rail for processes that are still running.
- A marker when the session was lost to a daemon restart.

Dock cards never show `stalled`, because they have no per-output timestamp.

### Background commands and jobs

A command you move to the background, a PowerShell job and a terminal no desktop shows sit in the same list, each with a drawing of what it is: server, tests, linter, build, script, monitor or job. Monitors, linters, tests and scripts are miniatures with the end of their output; servers and jobs are icons. **Always show as** in the item's menu changes that for the command, and a project can set it in its own config.

Press an item to open its output, with Stop beside it. Only running work is listed. A run that failed stays near the top, right after anything that needs you, until you have seen it, and says what it found: `2 failed`. The dock's menu lists what finished.

## Attention

Attention rises to the desktop tab and to an operating-system notification when something needs you. Nothing is raised for the tab you have open while the window has focus. Attention clears when you look at the tab.

## Reporting state from a program

Any program can report through the terminal itself, over local, WSL, or SSH, with nothing installed on the host:

| Sequence | Meaning |
| --- | --- |
| `OSC 9;text` | Notification. |
| `OSC 9;4;state;percent` | Progress (0 clear, 1 normal, 2 error, 3 indeterminate, 4 paused). |
| `OSC 777;notify;title;body` | Notification with title. |
| `OSC 1337;BeagleState=needs-input\|working\|idle` | Activity state. |
| `OSC 1337;BeagleStatus=text` | Status line. |

```bash
printf '\e]1337;BeagleStatus=building\a' > /dev/tty
```

The daemon also reads the screen for the permission prompts of Claude Code, Codex CLI, and Gemini CLI and marks those terminals `needs-input`.

## Work that outlives the window

The `bctl` command-line tool talks to the daemon directly:

```bash
bctl op start --host wsl://Ubuntu --cwd ~/src -- make test
bctl op list --running
bctl op wait <id> --timeout 600
bctl op cancel <id>
```

`op wait` exits with the operation's own exit code, 122 if the session server stopped while it ran, 124 if it is still running, 125 if unknown, and 130 if cancelled. The GUI does not need to be open.

A command cut off by a stop of the session server does not run again by itself. Start it with `--rerun` if it should.

## Driving terminals from a script or an agent

`bctl term` works on the terminals the daemon owns, so it needs no open window and takes `--host` like `op`:

```bash
bctl term list --needs-input          # which terminals are blocked on you (JSON)
bctl term read <id>                   # the visible screen as plain text
bctl term send <id> "yes" --enter     # type into it
bctl term key <id> ctrl-c             # press keys: enter, esc, tab, arrows, ctrl-<letter>
bctl term wait <id> --until idle --after-change --timeout 600
bctl term kill <id>
```

`term wait` exits 0 when the state is reached, 124 on timeout, and 125 if the terminal does not exist or ended first. `--after-change` ignores the state the terminal is in when you start waiting, so `send` followed by `wait --until idle` does not return before the program begins working. If another client is attached to the terminal, `send`, `key` and `kill` refuse and print the holder; repeat with `--force <clientId>` to override.

## Giving an agent these tools (MCP)

`bctl mcp` is a Model Context Protocol server on standard input and output. Register it with any MCP client:

```bash
claude mcp add beagleterm -- bctl mcp
```

It offers `terminal_list`, `terminal_read`, `terminal_send`, `terminal_key`, `terminal_wait`, `terminal_kill`, `run_command`, `operation_get`, `operation_wait` and `operation_cancel`. They are the `term` and `op` commands above, over the same daemon calls, and each takes an optional `host`. A refusal because another client holds the terminal comes back as a tool error that names the holder, so the agent can tell you before it passes `force`.

`bctl` is built from `tools/bctl`. The Windows package carries `bctl.exe` beside `BeagleTerm.exe`, and every WSL and SSH host receives a Linux build with the session server. Terminals that BeagleTerm starts have that directory at the end of `PATH`, so `bctl` works in them with no install step. To use it from a shell that BeagleTerm did not start, add the app directory (`%USERPROFILE%\.local\opt\beagle-term` after `tman install-win`) to your `PATH`.

Plain `dotnet run` and `dotnet build` runs put no `bctl` beside the daemon (the source publish scripts `tman publish-win` and `scripts/build.sh` build and place it beside the app and session server). Build it with `go build` in `tools/bctl`.
