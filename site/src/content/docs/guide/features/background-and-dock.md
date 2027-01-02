---
title: Background tasks and the dock
description: Keep jobs, bctl op commands, and terminals in the dock, read finished output later, and control them with bctl.
---

In BeagleTerm, a **session server** runs your work behind the scenes instead of the window owning it. That lets you keep jobs, `bctl op` commands, and terminals in the **dock** on the right side of the window, open running output with a click, and read finished output later. Failures wait in the dock until you see them, and you can start or drive the same work from scripts with `bctl`.

In a plain terminal, an hour-old build is buried somewhere up in the scrollback of the tab where you ran it, mixed in between other commands. In plain PowerShell, a background job doesn't show its output by itself—you have to ask for it with `Receive-Job`.

Each sidebar tab is a **desktop** with its own shell and terminals. Its **command bar** runs one **console command** at a time in that desktop's shell (PowerShell, or bash syntax run by PowerShell through PsBash). A **terminal** runs a program with its own screen or output stream—either started with `/x <program>` or opened automatically when BeagleTerm sees a tool that needs one, like `npm run dev` or `htop`—and it leaves your prompt free right away. The **dock** is a single column on the right side of the window that shows background jobs from all desktops alongside the open desktop's docked terminals.

## Try a job in the dock

To see a background job without blocking your prompt, paste this at the command bar:

```powershell
Start-Job -Name nightly-import -ScriptBlock { 1..12 | ForEach-Object { Start-Sleep 3; "imported $($_ * 100) rows" } }
```

Your prompt stays free right away. Once the job has run for 2 seconds, `nightly-import` appears in the dock. Click it to open its output view beside the dock, which updates by itself with a new line every 3 seconds—from `imported 100 rows` to `imported 1200 rows`—until the job finishes after 36 seconds and leaves the dock.

Open the dock's own `⋯` menu to read its full output afterward. You can close the BeagleTerm window while the job runs or after it ends. Reopen it, and that full output is still in that menu. If the dock is hidden when nothing is running, press `Ctrl+Shift+F` or use the status bar's `⋯ > Show the dock`.

Next, try a job that fails so you can see how BeagleTerm holds onto errors:

```powershell
Start-Job -Name unit-tests -ScriptBlock { "running 48 tests"; Start-Sleep 5; throw "2 failed" }
```

After 5 seconds, `unit-tests` fails and stays in the dock marked `failed`. Because you're at the window (a key, a click, or a pointer move in the last minute), once it sits in front of you for 8 seconds—or sooner if you click it to open its output—BeagleTerm counts it as seen and moves it into the dock's own `⋯` menu marked `(failed)`, with its full output still there. If a job fails while you're away, it waits in the dock until you come back.

## Putting work out of the way

![Background moves a deploy script aside but ls queues; /x npm run build leaves the prompt free, running as a miniature in the dock](film:send-to-background)

When a slow console command is taking up space on your desktop, click **Background** (tooltip "Move to background") beside `Running...` to move its block out of the way. It doesn't go to the dock. Instead, its block reads `(backgrounded)` and shows `✓` or its exit code once the command finishes.

Output printed after you click **Background** appears in that block. The command still holds the desktop's shell, so the command bar reads `Still running <command>... (type to queue)` and runs any lines you type after it finishes.

If you want your prompt free right away, start the work with `/x <program>` or `Start-Job` instead. Don't use bash `./build.sh &`, because it gets no dock item and its block just says `no output`; for a shell build, use `bctl op start`. Because a terminal already leaves your prompt free, docking it with the **Dock** button in its header or `Ctrl+Shift+D` only makes room on the desktop while the terminal keeps running.

## What the dock shows

The dock holds two kinds of entries:

- A **card** is a docked terminal belonging to the desktop you have open.
- An **item** is background work that appears on its own: a PowerShell job (`Start-Job`), a command started with `bctl op start`, or a terminal that no desktop shows.

### Docked terminal cards

When you dock a terminal, its card shows the project, the program, a live miniature of its screen, a ring for its state, and any status line or progress the program reports.

A card's state is one of five words: `Needs you`, `Quiet`, `Working`, `Idle`, or `Disconnected`.

- Click a card to bring the terminal to the front, or click `↗` to undock it.
- Click `×` on a card to **shut the process down**.

### Background items and display modes

PowerShell jobs, `bctl op start` commands, and terminals that no desktop shows appear in the dock automatically once they've run for 2 seconds, with no button needed.

Each item gets an icon for what it is: `server`, `tests`, `linter`, `build`, `script`, `monitor`, or `job`. Builds, monitors, linters, tests, scripts, and coding agents start as miniatures showing the end of their output, while servers, terminals, and other jobs start as icons.

To change how a command displays, pick **Always show `<command>` as a mini** or **Always show `<command>` as an icon** from its item's `⋯` menu, or set a `dock` rule in [Project config](../../../docs/features/project-config/).

### Opening items and reading job output

Click a job item to open its output view beside the dock. The view updates by itself as the job prints new lines, and it gives you **Refresh** to read the output again, **Stop** while the job is running or **Remove** once it has ended, and **✕** to close the view. Unlike `×` on a docked card, `✕` on an output view only closes the view and doesn't stop the job. Reading a job's output here also leaves it in the PowerShell job, so `Receive-Job` can still read it.

Click an item for a terminal that no desktop shows to open it on the desktop you currently have open.

### The three `⋯` menus

Because cards, items, and the dock itself each have a `⋯` menu, they're easy to mix up:

- A **card's `⋯`** opens more options for that docked terminal.
- An **item's `⋯`** switches that command between mini and icon display.
- The **dock's own `⋯`** holds finished jobs and dock-wide controls.

## When work ends and when it needs you

![Docked npm test failing while another desktop is open; its card waits with exit 1 until switching back and opening it](film:failed-until-seen)

Finished console commands stay on the desktop with `✓` or their exit code and their output. Finished `/x` terminals also keep their output and show an exit code such as `exit 1`. Those still in the console offer **Rerun**, **Fullscreen**, and **✕**; one in its own pane (for example, after it was docked) has no **Rerun** button. Reloading the window drops finished terminal blocks, while console commands return from command history with only their first rows.

- **Succeeded items** leave the dock and move to the dock's own `⋯` menu (for example, `beagle-demo: report (done)`, where `beagle-demo` is the project's name). Open an entry to read its output. That menu also holds **Clear finished (1)**, **Stop all N background jobs** (when two or more are running), and **Hide background work**.
- **Failed items** stay in the dock marked `failed` until you've seen them: either you open their output, or they sit in front of you for 8 seconds while you're at the window. While you're away, they wait in the dock. Once you've seen them, they move to the dock's own `⋯` menu marked `(failed)` (for example, `beagle-demo: unit-tests (failed)`), keeping their full output.
- **Failed docked terminals** (whose cards read something like `exit 1` or `test failed`) are the only failures that wait for their own desktop to be open. They stay in the dock until that desktop has been in front of you for 8 seconds. When a card leaves, the ended terminal and its output are gone from its desktop too—one you've opened stays as long as it's on screen—so open it if you need the output.

When work needs your attention, BeagleTerm marks its desktop's tab in the sidebar and lists it in the **Inbox** (beta); the mark clears when you view that desktop. The session server also watches terminal screens for Claude Code, Codex CLI, and Gemini CLI permission prompts and marks those terminals as needing you automatically.

If the BeagleTerm window isn't focused, your operating system shows a notification and Windows flashes the taskbar button. Nothing fires for the desktop you're already looking at in a focused window. An optional chime is off by default under **Settings > General > Notifications > Sound when something needs you**.

## Running and driving work from scripts with bctl

When you want to start commands or drive terminals from scripts and coding agents, use `bctl`. It's already on `PATH` in every terminal BeagleTerm starts and works even with the window closed; from a shell BeagleTerm didn't start, add the app's folder to `PATH`. Both `bctl op` and `bctl term` accept `--host` (such as `--host wsl://Ubuntu`).

Use `bctl op` to start, list, wait on, or cancel a command. Running `bctl op start` prints JSON that contains the operation's `<id>`—which you pass to `wait` or `cancel`—and shows the command in the dock as a live miniature:

```bash
bctl op start --host wsl://Ubuntu --cwd ~/src -- make test
bctl op list --running
bctl op wait <id> --timeout 600
bctl op cancel <id>
```

To watch a command's output stream without an interactive shell, pipe a new command into a read-only terminal:

```bash
npm run dev 2>&1 | bctl term create --readonly --from-stdin --title web --desktop Dev
```

A read-only terminal takes no typing and runs nothing itself, so ending the command that feeds it ends the stream. With `--desktop`, the open window shows it on that desktop; without `--desktop`, it waits in the dock. After the stream reaches EOF, the terminal stays open unless you pass `--close-on-eof`. A read-only terminal shows what is piped into it when it's created, and two terminals that are already running can't be connected.

Use `bctl term` to inspect a terminal's screen, type into it, or wait for it to settle. Run `bctl term list` to print JSON that contains each terminal's `<id>` (or add `--needs-input` to list only terminals waiting on you):

```bash
bctl term list --needs-input          # which terminals are blocked on you (JSON)
bctl term read <id>                   # the visible screen as plain text
bctl term send <id> "yes" --enter     # type into it
bctl term key <id> ctrl-c             # press keys: enter, esc, tab, arrows, ctrl-<letter>
bctl term wait <id> --until idle --after-change --timeout 600
bctl term kill <id>
```

Pass `--after-change` to ignore the state the terminal is already in when you start waiting, so a `send` followed by `wait --until idle` doesn't return before the program starts working. If another client is attached to that terminal, `send`, `key`, and `kill` refuse and print that client's ID; pass `--force <clientId>` with the reported ID to override.

Both `wait` commands report their outcome through their exit code:

| Exit code | `bctl op wait` | `bctl term wait` |
| --- | --- | --- |
| `0` | The command exited with `0` | The terminal reached the target state |
| Command's non-zero code | The command's own exit code | — |
| `122` | The session server stopped while the operation was running | — |
| `124` | The command is still running when `--timeout` expires | `--timeout` expired before the state was reached |
| `125` | The operation ID is unknown | The terminal doesn't exist or ended first |
| `130` | The operation was canceled | — |

If the session server stops while an operation is running, the command doesn't run again by itself and `bctl op wait` exits with `122`. With `bctl op start --rerun`, the session server runs it again from the start. Even then, command lines that push, publish, deploy, or merge never repeat.

See the [bctl reference](../../reference/bctl/) for all flags, or the [agent plugin](../../agents/plugin/) and [MCP tools reference](../../reference/mcp-tools/) to give coding agents the same controls as MCP tools.

## Reporting state from a program

Any program or script can print escape sequences (OSC, operating system commands) to report notifications, progress, or status from local, WSL, or SSH terminals, with nothing extra installed; they start with ESC ] and end with BEL, as in the sample below.

| Escape sequence | Meaning |
| --- | --- |
| `OSC 9;text` | Notification |
| `OSC 9;4;state;percent` | Progress (`0` clear, `1` normal, `2` error, `3` indeterminate, `4` paused) |
| `OSC 777;notify;title;body` | Notification with title |
| `OSC 1337;BeagleState=needs-input\|working\|idle` | Activity state |
| `OSC 1337;BeagleStatus=text` | Status line |

For example, to set a terminal's status line from a shell script, print the sequence to `/dev/tty`:

```bash
printf '\e]1337;BeagleStatus=building\a' > /dev/tty
```

## What outlives the window

Closing the BeagleTerm window doesn't stop any of these jobs, operations, or terminals, because the session server owns them. Stopping the session server or rebooting the machine does end them all; see [Persistence](../../features/persistence/).

After a session server restart, plain shells reopen, while jobs are gone. A command or program that was cut off does not restart on its own (its terminal offers **Run again**), unless it is an operation started with `--rerun`. A program that must stay on should be a service, which comes back after a crash, a session server restart, or a reboot; see [Services](../../features/services/).
