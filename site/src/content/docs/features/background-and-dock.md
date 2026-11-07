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

The `beaglectl` command-line tool talks to the daemon directly:

```bash
beaglectl op start --host wsl://Ubuntu --cwd ~/src -- make test
beaglectl op list --running
beaglectl op wait <id> --timeout 600
beaglectl op cancel <id>
```

`op wait` exits with the operation's own exit code, 124 if it is still running, 125 if unknown, and 130 if cancelled. The GUI does not need to be open.

`beaglectl` is built from `tools/beaglectl`. The Windows package carries `beaglectl.exe` beside `BeagleTerm.exe`, and every WSL and SSH host receives a Linux build with the session server. Terminals that BeagleTerm starts have that directory at the end of `PATH`, so `beaglectl` works in them with no install step. To use it from a shell that BeagleTerm did not start, add the app directory (`%USERPROFILE%\.local\opt\beagle-term` after `tman install-win`) to your `PATH`.

Builds run from a source checkout, rather than a release package, put no `beaglectl` beside the daemon. Build it with `go build` in `tools/beaglectl`.
