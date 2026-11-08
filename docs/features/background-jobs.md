---
id: background-jobs
title: Background Jobs & PTY Sessions
sidebar_label: Background Jobs
sidebar_position: 7
---

# Background Jobs & PTY Sessions

The Background Tasks sidebar (`BackgroundSidebar.svelte`) lists work that is running
outside the command you are looking at. For the dock of live terminal cards and the `beaglectl
op` CLI, see the reference site's "Background tasks and the dock" page.

## Sidebar

The header shows "Background Tasks" and a count of running items. When there is at least one
item it also has **Stop All** (shown only while something is running) and **Clear All**.
With nothing to show it displays "No background tasks".

The sidebar has these sections, each a list of expandable cards:

| Section | Source | Component |
|---------|--------|-----------|
| Notifications | Background notifications; a Clear button and a Dismiss button per item | `BackgroundNotifications.svelte` |
| Backgrounded Commands | A running command moved to the background | `BackgroundProcessList.svelte` |
| PowerShell Jobs | Jobs created in the session, such as `Start-Job` | `BackgroundJobList.svelte` |
| Sessions | PTY sessions | `BackgroundPtyList.svelte` |
| Agent chat indicators | Open agent chats, with a button to bring one to the foreground and one to close it | `BackgroundChatIndicators.svelte` |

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

### PTY sessions

Each card shows its state (running, detached or exited), a transport badge (SSH, Docker or
WSL) when the session is remote, and can be renamed by double-clicking the name. An expanded
card shows the command, host, PID and status and has these buttons:

| State | Buttons |
|-------|---------|
| Running | **Bring to foreground** (when not the active session), **Detach** (the process stays alive), **Close** |
| Detached | **Reattach**, **Close** |
| Exited | **Close** (removes the card) |

## PTY slash commands

See [Terminal Modes](/features/terminal-modes#session-commands). In short: `/x` starts a
PTY, `/sessions` lists them, `/attach`, `/detach`, `/fg`, `/kill` and `/rename` manage them.
`/bg` only prints that PTY sessions are inline. There is no `/pty` or `/jobs` command.

## Not documented here

The previous version of this page described cmdlets (`Watch-BeagleProcess`,
`Get-BeagleHandles`, `Invoke-BeagleKillTree`), tmux key bindings and a `jobs { }` /
`pty { }` configuration block. None of them exist in the source, so they were removed.
