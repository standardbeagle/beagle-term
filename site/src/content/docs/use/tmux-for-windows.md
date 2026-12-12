---
title: tmux for Windows
description: "Three ways to get tmux for Windows: tmux inside WSL, Zellij on Windows, or BeagleTerm's session server. See what survives, when to pick each, and the limits."
head:
  - tag: title
    content: tmux for Windows - what actually works today | BeagleTerm
---

There are three common ways to get tmux for Windows, meaning sessions that keep running when you close the terminal: run tmux inside WSL, run Zellij on Windows, or use a terminal with a built-in session server, such as BeagleTerm. Pick the one that matches where your shells run and what you want to maintain.

:::note[Choose tmux or Zellij instead if...]
- Your remote hosts are macOS or ARM Linux: BeagleTerm's remote session server supports Linux x64 only, while tmux and Zellij run on those hosts over plain SSH.
- You already use tmux on Linux or WSL and want to keep your current Windows terminal.
- You want a terminal-only multiplexer you can attach to from any SSH client (or, with Zellij, a browser) without switching desktop terminals.
:::

## tmux for Windows: the short answer

| Approach | Native Windows shells survive window close | WSL and Linux SSH hosts | Manual host install | Agent alerts and Inbox |
| --- | --- | --- | --- | --- |
| **tmux inside WSL** | No (WSL shells only) | Yes, via SSH to hosts running tmux | Yes, install tmux on every host | Not documented in the sources checked |
| **Zellij on Windows** | Not documented in the sources checked (native Windows support since 0.44; resurrection re-runs commands) | Yes, via SSH to hosts running Zellij | Yes, install Zellij on every host | Not documented in the sources checked |
| **BeagleTerm** | Yes, local session server owns terminals | Yes, Linux x64 hosts via `/wsl` and `/workspace` | No on Linux x64 (BeagleTerm deploys its session server on connect) | Yes (five states, dock, Inbox, optional phone client) |

<!-- SCREENSHOT: tmux-for-windows-diagram.png | Optional side-by-side diagram contrasting Window -> SSH -> host tmux vs BeagleTerm Window -> local/WSL/SSH session server daemons, 1200x600 -->

## tmux inside WSL

tmux is a long-established multiplexer on Linux and macOS. On Windows, install it inside a WSL distribution and open WSL from Windows Terminal or another terminal app.

- **Works well:** shells, builds, and coding agents inside WSL keep running when you close the terminal window; you can attach to tmux over SSH on macOS and ARM Linux hosts using the same `.tmux.conf` and key bindings.
- **Falls short:** native Windows shells (PowerShell, `cmd`, Windows builds) do not live inside WSL's tmux server, so closing the window still ends them. You also install and maintain tmux on every distro and SSH host, and port forwarding, file upload, and agent-prompt handling are not documented in the tmux sources checked, so plan to set those up separately.

## Zellij on Windows

Zellij is a standalone terminal multiplexer. Zellij 0.44 (2026) added native Windows support, and Zellij has a browser client. <!-- VERIFY: release that introduced the Zellij browser client --> Its session resurrection re-runs commands after a session ends, which is different from returning to a process that kept running.

<!-- NEEDS SOURCE: dated upstream release notes check for Zellij Windows support and current version (compare/multiplexers.md lists 0.45 as of 2026-11-06; launch-plan.md lists 0.44 for Windows and browser client in 2026) -->

- **Works well:** native Windows support without keeping everything inside WSL, and a browser client for reaching sessions from another device.
- **Falls short:** remote hosts still need Zellij installed and managed by you. Automatic SSH port forwarding, drag-and-drop file upload, and an Inbox for coding agents are not documented in the sources checked.

## A terminal with a session server (BeagleTerm)

BeagleTerm puts the tmux client-server model inside a desktop terminal. A session server owns every terminal, coding-agent chat, desktop layout, and command history; the window only attaches and detaches.

- **Local Windows and Linux sessions:** close the window or press `Ctrl+W` on a tab to detach it; work keeps running and detached tabs return from the sidebar's Detached list.
- **WSL and SSH hosts with no host setup:** `/wsl` and `/workspace user@host` deploy BeagleTerm's session server on first connect. The host must run Linux x64.
- **Screen repaint on reattach:** the server runs a terminal emulator per PTY, so `htop`, `vim`, and any Sixel or iTerm2 inline image still on screen come back as they were.
- **Remote helpers and agent Inbox:** SSH workspaces detect listening TCP ports for the Ports drawer, drag-and-drop uploads files over the connection, and terminals report activity states (`disconnected`, `needs-input`, `stalled`, `working`, `ready`) to the dock and Inbox.

See [Persistence](../../guide/features/persistence/) and [Remoting](../../guide/features/remoting/) for details.

## Using tmux inside BeagleTerm

You can keep using tmux beside BeagleTerm, and tools that drive tmux work without extra setup:

- **Real tmux on a host:** `/ssh user@host` opens a raw SSH terminal where you attach to tmux as usual. Inside a BeagleTerm terminal, bare `tmux`, attached `tmux new-session`, `tmux attach`, and `-L`/`-S` targeting another server pass through to a real `tmux` binary when installed.
- **Built-in tmux for agent teams:** every BeagleTerm terminal from a release build sets `TMUX` and `TMUX_PANE` and puts a tmux shim first on `PATH`. It answers the commands agent tools rely on, such as `split-window`, `new-window`, `send-keys`, `capture-pane`, `list-panes`, `select-layout`, `resize-pane`, and `kill-pane`. The [`beaglectl tmux` reference](../../guide/reference/beaglectl/#tmux) lists the rest.
- **Panes become tiles:** Claude Code agent teams and other tmux-driving tools open teammates as visible tiles (up to 12 tiled panes per desktop; more become taskbar tabs), and new windows open as desktops. Set `BEAGLE_FAKE_TMUX=off` to opt out.

See [Coding agents](../../guide/features/coding-agents/) and [`beaglectl tmux`](../../guide/reference/beaglectl/#tmux).

## Which to choose

- **Pick tmux inside WSL** if all your work already lives in WSL and Linux SSH hosts, you already know tmux, and you do not want a new desktop terminal.
- **Pick Zellij on Windows** if you want a standalone multiplexer on Windows and Linux hosts, prefer staying in your current terminal emulator, and are comfortable installing Zellij on each host.
- **Pick BeagleTerm** if you want persistent local, WSL, and Linux x64 SSH sessions out of the box with no host install, automatic SSH port forwarding, and one Inbox for coding agents.

For a side-by-side comparison of persistence, host setup, and network roaming, see [BeagleTerm vs tmux and Zellij](../../compare/tmux-zellij/) and [Multiplexers and remote tools](../../compare/multiplexers/).

## Sources

Competitor facts on this page were checked on the dates below. Check upstream release notes before deciding:

- **tmux (3.8) and Zellij (0.45):** checked 2026-11-06 against each project's documentation; see [Multiplexers and remote tools](../../compare/multiplexers/).
- **Zellij native Windows support (0.44) and browser client:** recorded 2026-12-12 from a secondary summary, not yet checked against Zellij's release notes. <!-- NEEDS SOURCE: link the Zellij release notes, version and date checked -->

## Limits

- Remote session-server hosts must be Linux x64. ARM64 Linux and macOS hosts are not supported for `/workspace`.
- Automatic port forwarding applies to SSH workspace connections only, TCP only, and ends when the window closes.
- A machine reboot or a session server restart ends running processes. History, transcripts, and desktop layouts stay on disk. On Windows, applying an in-app update restarts the local session server.
- Read the full [Limitations](../../guide/reference/limitations/) page before depending on BeagleTerm.

To try BeagleTerm on Windows 11 or Linux x64, follow the [Install guide](../../guide/install/).
