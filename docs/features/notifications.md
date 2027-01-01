---
id: notifications
title: Notifications System
sidebar_label: Notifications
sidebar_position: 6
---

# Notifications System

BeagleTerm alerts you to events from background processes, session server checks, terminals, agents, and scripts.

## Overview

A signal shows in the places that fit where you are:

- **Desktop's row**: Shows an attention mark when something on a desktop you are not looking at needs you or has news.
- **Operating system notification**: Sent when BeagleTerm's window is in the background. On Linux this needs libnotify.
- **Sidebar Inbox**: Collects what needs you: questions, approvals, and notices.
- **Toast**: Appears in the window for the result of something you did there. You can dismiss it.
- **Sound**: An optional chime, see [Notification Settings](#notification-settings).
- **Phone**: A paired phone can get a push.

A command that succeeds raises nothing by itself. A program can raise a notification with the terminal sequences OSC 9, OSC 777 or OSC 99, or from an interactive terminal with `bctl activity status`.

## Checks and Input Detection

The session server's checks recognize builds, test runs, and compiler errors whether or not a window is attached. A failed check raises the desktop's attention mark and, when the window is in the background, an operating system notification. Only commands BeagleTerm starts itself are checks, not those typed inside an interactive shell. See [Checks](./checks.md).

To decide whether a program waits for input, the session server uses the terminal's screen and cursor.

## Posting Notices

An agent or script posts a notice with `bctl notice post`. The notice appears in the Inbox.

```bash
bctl notice post --title "Build complete"
```

A notice of this kind waits in the Inbox to be read and raises no attention. One posted with `--kind action` does.

Run `bctl notice --help` for posting options and the commands to list, withdraw or wait for notices.

## Notification Severities

A notice has one of three severities: `info`, `warning` or `error`. A toast in the window can also be `success`.

## Notification Settings

**Settings > General > Notifications** provides two options:

- **Sound when something needs you**: Plays a short chime when a terminal or agent starts waiting on you while you are on another tab or window. Off by default.
- **Agent diagnostics**: Reports how long an agent has been silent while it owes a reply. Off by default.
