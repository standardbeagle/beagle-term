---
title: tmux for Windows
description: "Three ways to get tmux for Windows: tmux inside WSL, Zellij on Windows, or BeagleTerm's session server. See what survives, when to pick each, and the limits."
head:
  - tag: title
    content: tmux for Windows - what actually works today | BeagleTerm
---

There are three common ways to get tmux-style persistent sessions on Windows: run tmux inside WSL, run Zellij on Windows, or use a terminal with a built-in session server, such as BeagleTerm. Pick the one that matches where your shells run and what you want to maintain.

:::note[Choose tmux or Zellij instead if...]
- Your remote hosts are macOS or ARM Linux: BeagleTerm's remote session server supports Linux x64 only, while tmux and Zellij run on those hosts over plain SSH.
- You already use tmux on Linux or WSL and want to keep your current Windows terminal.
- You want a terminal-only multiplexer you can attach to from any SSH client (or, with Zellij, a browser) without switching desktop terminals.
:::

## tmux for Windows: the short answer

| Approach | Native Windows shells survive window close | WSL and SSH Linux hosts | Host install required | Agent attention and Inbox |
| --- | --- | --- | --- | --- |
| **tmux inside WSL** | No (WSL shells only) | Yes, via SSH to hosts running tmux | Yes, install tmux on every host | Not documented in the sources checked |
| **Zellij on Windows** | Native Windows support added in 2026 (0.44); whether Windows sessions survive window close is not covered in the sources checked. Session resurrection re-runs commands rather than keeping the process | Yes, via SSH to hosts running Zellij | Yes, install Zellij on every host | Not documented in the sources checked |
| **BeagleTerm** | Yes, local session server owns terminals | Yes, Linux x64 hosts via `/wsl` and `/workspace` | No for Linux x64 (session server deployed on connect) | Yes (five states, dock, Inbox, optional phone client) |

<!-- SCREENSHOT: tmux-for-windows-diagram.png | Optional side-by-side diagram contrasting Window -> SSH -> host tmux vs BeagleTerm Window -> local/WSL/SSH session server daemons, 1200x600 -->

## tmux inside WSL

tmux is the reference multiplexer on Unix systems. On Windows, install it inside a WSL distribution and open WSL from Windows Terminal or another terminal app.

- **Works well:** shells, builds, and coding agents inside WSL keep running when you close the terminal window; you can attach to tmux over SSH on macOS and ARM Linux hosts using the same `.tmux.conf` and key bindings.
- **Falls short:** native Windows shells (PowerShell, `cmd`, Windows builds) do not live inside WSL's tmux server, so closing the window still ends them. You also install and maintain tmux on every distro and SSH host, and the tmux sources checked document no port forwarding, file upload, or agent-prompt handling, so you set those up separately.

## Zellij on Windows

Zellij is a terminal multiplexer. In 2026, Zellij 0.44 added native Windows support and a browser client. Zellij also provides session resurrection, which re-runs commands rather than keeping the original process.

<!-- NEEDS SOURCE: dated upstream release notes check for Zellij Windows support and current version (compare/multiplexers.md lists 0.45 as of 2026-11-06; launch-plan.md lists 0.44 for Windows and browser client in 2026) -->

- **Works well:** native Windows support without keeping everything inside WSL, and a browser client for reaching sessions from another device.
- **Falls short:** remote hosts still need Zellij installed and managed by you. Automatic SSH port forwarding, drag-and-drop file upload, and an Inbox for coding agents are not documented in the sources checked.

## A terminal with a session server (BeagleTerm)

BeagleTerm puts the tmux client-server model inside a desktop terminal. A session server owns every terminal, coding-agent chat, desktop layout, and command history; the window only attaches and detaches.

- **Local Windows and Linux sessions:** close the window or press `Ctrl+W` on a tab to detach it; work keeps running and detached tabs return from the sidebar's Detached list.
- **WSL and SSH hosts with no host setup:** `/wsl` and `/workspace user@host` deploy BeagleTerm's session server on first connect (framework-dependent if .NET 10 is present, otherwise self-contained).
- **Screen repaint on reattach:** the server runs a terminal emulator per PTY, so `htop`, `vim`, and Sixel or iTerm2 inline images while on screen return intact.
- **Remote helpers and agent Inbox:** SSH workspaces detect listening TCP ports for the Ports drawer, drag-and-drop uploads files over the connection, and terminals report activity states (`disconnected`, `needs-input`, `stalled`, `working`, `ready`) to the dock and Inbox.

See [Persistence](../../guide/features/persistence/) and [Remoting](../../guide/features/remoting/) for details.

## Using tmux inside BeagleTerm

You can keep using tmux beside BeagleTerm, and tools that drive tmux work without extra setup:

- **Real tmux on a host:** `/ssh user@host` opens a raw SSH terminal where you attach to tmux as usual. Inside a BeagleTerm terminal, bare `tmux`, attached `tmux new-session`, `tmux attach`, and `-L`/`-S` targeting another server pass through to a real `tmux` binary when installed.
- **Built-in tmux for agent teams:** every packaged BeagleTerm terminal sets `TMUX` and `TMUX_PANE` (`%N`) and puts `tmux-shim/` first on `PATH` (backed by `beaglectl tmux`). It answers `split-window`, `new-window`, `new-session -d`, `send-keys`, `capture-pane`, `list-panes`, `list-windows`, `select-layout`, `select-pane`, `resize-pane`, `swap-pane`, `break-pane`, `join-pane`, `rename-window`, `respawn-pane`, `kill-pane`, `display-message`, `show-options`, `has-session`, and `wait-for`.
- **Panes become tiles:** Claude Code agent teams and other tmux-driving tools open teammates as visible tiles (up to 12 tiled panes per desktop; more become taskbar tabs), and new windows open as desktops. Set `BEAGLE_FAKE_TMUX=off` to opt out. Packaged builds (releases, `scripts/build.sh`, `tman publish-win`) ship the shim in WSL/SSH payloads; a plain debug build's payloads do not.

See [Coding agents](../../guide/features/coding-agents/) and [`beaglectl tmux`](../../guide/reference/beaglectl/#tmux).

## Which to choose

- **Pick tmux inside WSL** if all your work already lives in WSL and Linux SSH hosts, you already know tmux, and you do not want a new desktop terminal.
- **Pick Zellij on Windows** if you want a standalone multiplexer on Windows and Linux hosts, prefer staying in your current terminal emulator, and are comfortable installing Zellij on each host.
- **Pick BeagleTerm** if you want persistent local, WSL, and Linux x64 SSH sessions out of the box with no host install, automatic SSH port forwarding, and one Inbox for coding agents.

For a side-by-side comparison of persistence, host setup, and network roaming, see [BeagleTerm vs tmux and Zellij](../../compare/tmux-zellij/) and [Multiplexers and remote tools](../../compare/multiplexers/).

## Sources

Competitor facts on this page come from project documentation and release notes checked on the dates below. Check upstream before deciding:

- **tmux (3.8) and Zellij (0.45):** checked 2026-11-06; see [Multiplexers and remote tools](../../compare/multiplexers/).
- **Zellij 0.44 Windows support and browser client (2026):** noted in project market research on 2026-12-12.

## Limits

- Remote session-server hosts must be Linux x64. ARM64 Linux and macOS hosts are not supported for `/workspace`.
- Automatic port forwarding applies to SSH workspace connections only, TCP only, and ends when the window closes.
- A machine reboot or a session server restart ends running processes. History, transcripts, and desktop layouts stay on disk. On Windows, applying an in-app update restarts the local session server.
- Read the full [Limitations](../../guide/reference/limitations/) page before depending on BeagleTerm.

To try BeagleTerm on Windows 11 or Linux x64, follow the [Install guide](../../guide/install/).
