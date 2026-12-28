---
id: notifications
title: Notifications System
sidebar_label: Notifications
sidebar_position: 6
---

# Notifications System

BeagleTerm alerts you to events from background processes, session server checks, terminals, agents, and scripts.

## Overview

Notifications reach you in three places:

- **Toast**: Appears in the window. You can dismiss it.
- **Sidebar Inbox**: Collects what needs you: questions, approvals, and notices.
- **Desktop tab**: Shows an attention mark when something on it needs you.

## Built-in Watch Rules

Watch rules match each output line, one rule after another. BeagleTerm includes two built-in watch rules, and you cannot configure them.

| Rule | Match | Behavior |
|------|-------|----------|
| Dev Server Ready | `Local: <http or https url>`, as Vite prints, on background processes and jobs (not terminal output) | Raises a `success` notification titled "Server Ready" with the URL. Goes away after 10 seconds. |
| Vite HMR Update | `hmr update <file>` from a tool named `vite` | Ambient: BeagleTerm records it and raises no toast. |

## Checks and Input Detection

The session server's checks recognize builds, test runs, and compiler errors whether or not a window is attached. A failed check raises a notification. See [Checks](./checks.md).

To decide whether a program waits for input, the session server uses the terminal's screen and cursor, not a watch rule.

## Posting Notices

An agent or script posts a notice with `bctl notice post`. The notice appears in the Inbox.

```bash
bctl notice post --title "Build complete"
```

Run `bctl notice --help` for posting options and the commands to list, withdraw or wait for notices.

## Notification Severities

Notifications have four severities:

- `info`
- `success`
- `warning`
- `error`

## Notification Settings

**Settings > General > Notifications** provides two options:

- **Sound when something needs you**: Plays a short chime when a terminal or agent starts waiting on you while you are on another tab or window. Off by default.
- **Agent diagnostics**: Reports how long an agent has been silent while it owes a reply. Off by default.
