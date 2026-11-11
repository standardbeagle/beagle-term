---
id: background-jobs
title: Background Jobs & PTY Sessions
sidebar_label: Background Jobs
sidebar_position: 7
---

# Background Jobs & PTY Sessions

The dock (`DockSidebar.svelte`, the right rail) is the one place for work running outside the
command you are looking at. It used to share the job with a second panel, "Background Tasks";
that panel is gone, and its sections are part of the dock. For the `beaglectl op` CLI, see the
reference site's "Background tasks and the dock" page.

## The dock

The status bar's **DOCK** button shows and hides it, and is highlighted while the dock holds
anything. The dock shows itself when new work arrives: a process is docked or backgrounded,
a job starts, a command is moved to the background, a chat is sent to the background. The
notification bell opens it too. Hiding it while it holds work keeps it hidden until something
new arrives. Collapse (») shrinks it to a column of docked-process icons.

The header shows "Dock" and a count of what it holds (notifications are not counted). While it
holds background commands, jobs or chats it also has **Clear** (finished commands and jobs,
backgrounded chats) and, while one is running, **Stop**. Neither touches a docked process.
With nothing to show it displays "Nothing on the dock".

Its sections, top to bottom:

| Section | Source | Component |
|---------|--------|-----------|
| Notifications | Background notifications; a Clear button and a Dismiss button per item | `BackgroundNotifications.svelte` |
| Tasks | The desktop's `/task` workers | `TaskPanel.svelte` |
| Docked processes | Processes docked or backgrounded on this desktop, as live cards | `DockCard.svelte` |
| Agent chat indicators | Backgrounded agent chats, with a button to bring one to the foreground and one to close it | `BackgroundChatIndicators.svelte` |
| Backgrounded Commands | A running command moved to the background | `BackgroundProcessList.svelte` |
| PowerShell Jobs | Jobs created in the session, such as `Start-Job` | `BackgroundJobList.svelte` |

Backgrounding a terminal docks it: it used to be listed under a "Sessions" section of the old
panel while a docked one was a card here, two names for one idea.

### Backgrounded commands

While a command is running, a **Background** button ("Move to background") appears beside
"Running...". Each card shows the command, its duration and its exit code. Clicking the
header expands it. An expanded card has:

- a refresh button for the output,
- **Kill** while the command runs, or **Remove** once it has finished,
- the output, including object tables and widgets, with a notice when earlier output was
  discarded to bound memory.

The x button on the header kills a running command and removes the card.

### PowerShell jobs

A job started in the session (for example `Start-Job -Name collector -ScriptBlock { ... }`)
is announced by the session and listed with its job id, duration and state. An expanded
card has **Receive** (reads output produced since the last read), **Stop** while the job
runs, and **Remove** once it has finished. Output is shown as lines, with errors and
warnings listed separately.

### Docked processes

A backgrounded or docked terminal is a card with its activity ring, its status or progress
when the program reports one, and a live miniature of its last lines. Clicking the card brings
the process to the front; **↗** undocks it. Rename, kill and the rest live on the process's tab
in the taskbar, as for any process.

## PTY slash commands

See [Terminal Modes](/features/terminal-modes#session-commands). In short: `/x` starts a
PTY, `/sessions` lists them, `/attach`, `/detach`, `/fg`, `/kill` and `/rename` manage them.
`/bg` only prints that PTY sessions are inline. There is no `/pty` or `/jobs` command.

## Not documented here

The previous version of this page described cmdlets (`Watch-BeagleProcess`,
`Get-BeagleHandles`, `Invoke-BeagleKillTree`), tmux key bindings and a `jobs { }` /
`pty { }` configuration block. None of them exist in the source, so they were removed.
