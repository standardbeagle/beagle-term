---
id: background-jobs
title: Background Jobs & PTY Sessions
sidebar_label: Background Jobs
sidebar_position: 7
---

# Background Jobs & PTY Sessions

The dock (`DockSidebar.svelte`, the right rail) is the one place for work running outside the
command you are looking at. It used to share the job with a second panel, "Background Tasks";
that panel is gone, and its sections are part of the dock. For the `bctl op` CLI, see the
reference site's "Background tasks and the dock" page.

## The dock

**Show the dock** / **Hide the dock** in the status bar's **More** menu (or `Ctrl+Shift+F`)
shows and hides it. When the dock is hidden and holds something, the **More** button shows a
dot. Hiding it while it holds work keeps it hidden: a job or a task
arriving does not bring it back.

It is one list of items, each a miniature or an icon:

| Item | Source | Component |
|------|--------|-----------|
| Docked process | A terminal or agent chat docked on this desktop | `DockCard.svelte` |
| Background work | A PowerShell job, a terminal no desktop shows | `DockWorkItem.svelte` |

The desktop's `/task` workers have a column of their own
(`TaskPanel.svelte`), because their order is the user's.

A terminal gets here with the **Dock** button in its header, or `Ctrl+Shift+D`. The **Background**
button beside "Running..." docks nothing (see [below](#background-work)).

### Background work

Background work had a column of lists; now each piece is an item beside the docked terminals.
It leads with its project, has a drawing of what it is (server, tests, linter, build, script,
monitor, job) in the project's colour, and says how long it has run.

- **Kind and first view are the session server's answer**, `process.describeWork`
  (`WorkKindRule`): what it knows of the program first, a short list of names last. Builds,
  monitors, linters, tests, scripts and agents start as miniatures with the end of their output;
  servers, terminals and other jobs start as icons. A `dock` line in
  [project config](/features/project-config) overrides it, and
  **Always show as ...** in an item's menu overrides both, for that command
  (`dock.itemViews`).
- **Pressing an item opens its output** beside the dock (`WorkOutputPanel.svelte`), with Refresh,
  Stop or Remove, and an X that closes it. A terminal is shown on the desktop instead.
- **Only running work is drawn**, once it has stayed two seconds. One that failed stays, right
  after the terminals that need the user, until it has been seen: its output opened, or a few
  seconds in front of the user (`dock-work.svelte.ts`). That it was seen is kept with its record,
  so a reload does not show it again.
- **Nothing is dropped when it finishes.** The dock's ⋯ menu lists what finished, clears it, stops
  all of it, and hides or shows background work (`dock.backgroundWork`).

While a command is running, a **Background** button ("Move to background") appears beside
"Running...". It only puts the command out of the way: a console command keeps the shell until it
ends, so the command bar says "Still running ..." and the next line waits. What it prints from then on
still goes to its block, which shows in the end how it went. A program in its own
terminal (`/x htop`) leaves the prompt free from the start. A job started in the session (for example
`Start-Job -Name collector -ScriptBlock { ... }`) is announced by the session. Reading a job's
output here leaves it in the job: `Receive-Job` still gets it.

### Docked processes

A docked terminal is a card with its activity ring, its status or progress
when the program reports one, and a live miniature of its last lines. Clicking the card brings
the process to the front; **↗** undocks it. **×** shuts the process down. The
**⋯** menu offers **Shut down…**, **Bring to front** and, where available, options to move the
process to another column. Terminals running Claude Code also offer **Open as chat panel**.
Rename and the rest live on the process's tab in the taskbar, as for any process.

## PTY slash commands

See [Terminal Modes](/features/terminal-modes#session-commands). In short: `/x` starts a
PTY. Go to and the sidebar find one and bring it forward, the sidebar renames it, and the
sidebar and the dock end it. There is no `/pty` or `/jobs` command.

## Not documented here

The previous version of this page described cmdlets (`Watch-BeagleProcess`,
`Get-BeagleHandles`, `Invoke-BeagleKillTree`), tmux key bindings and a `jobs { }` /
`pty { }` configuration block. None of them exist in the source, so they were removed.
