---
title: tmux for Windows
description: "Three ways to get tmux for Windows: tmux inside WSL, Zellij on Windows, or BeagleTerm's session server. See what survives, when to pick each, and the limits."
head:
  - tag: title
    content: tmux for Windows - what actually works today | BeagleTerm
---

If you want tmux for Windows, meaning sessions that keep running when you close the terminal, there are three common options: tmux inside WSL, Zellij, or a terminal with a built-in session server, such as BeagleTerm. tmux in WSL keeps WSL shells running. Zellij has run natively on Windows since 0.44, and its docs say a detached session keeps running. BeagleTerm keeps native Windows shells running and deploys its session server to Linux x64 WSL and SSH hosts for you. Pick by where your shells run and how much you are willing to install on each host.

:::note[Choose tmux or Zellij instead if...]
- Your remote hosts are macOS or ARM Linux: BeagleTerm's remote session server supports Linux x64 only, while tmux and Zellij install on the host itself, so check their builds for your CPU.
- You already use tmux on Linux or WSL and want to keep your current Windows terminal.
- You want a terminal-only multiplexer you can attach to from any SSH client (or, with Zellij, a browser) without switching desktop terminals.
- You want the same multiplexer on native Windows and on every host: Zellij runs natively on Windows as well as on Linux and macOS.
:::

## Quick comparison

| Approach | Native Windows shells survive window close | WSL and Linux SSH hosts | You install it on each host | Agent alerts and Inbox |
| --- | --- | --- | --- | --- |
| **tmux inside WSL** | No. tmux keeps shells running inside WSL; shells started directly in Windows are outside it | Yes: run tmux in WSL, or over SSH on a remote host | Yes, in each distro or host where you want persistent sessions | Not documented in the sources checked |
| **Zellij on Windows** | Yes: native on Windows since 0.44; the docs say Detach leaves the session running and list no Windows exception | Yes, via SSH to hosts running Zellij, or from its browser client | Yes, install Zellij on every host | Yes: an inbox of panes that need you (since 0.46), fed by Claude Code, Codex CLI, and others |
| **BeagleTerm** | Yes, local session server owns terminals | Yes, Linux x64 hosts via `/wsl` and `/workspace` | No: BeagleTerm deploys its session server to Linux x64 hosts on connect | Yes (five states, dock, Inbox, optional phone client) |

<!-- SCREENSHOT: tmux-for-windows-diagram.png | Optional side-by-side diagram contrasting Window -> SSH -> host tmux vs BeagleTerm Window -> local/WSL/SSH session server daemons, 1200x600 -->

## tmux inside WSL

tmux is a long-established multiplexer on Linux and macOS. On Windows, install it inside a WSL distribution and open WSL from Windows Terminal or another terminal app.

- **Works well:** shells, builds, and coding agents inside WSL keep running when you close the terminal window; and the same `.tmux.conf` and key bindings work on any other host where you run tmux.
- **Falls short:** native Windows shells (PowerShell, `cmd`, Windows builds) do not live inside WSL's tmux server, so closing the window still ends them. tmux's own platform list (OpenBSD, FreeBSD, NetBSD, Linux, macOS, Solaris) does not include Windows. You also install and maintain tmux on every distro and SSH host, and pair it with separate tools for port forwarding (`ssh -L`) and file transfer (`scp`).

## Zellij on Windows

Zellij is a terminal multiplexer that since 0.46 (2026-11-11) also ships its own desktop terminal (`zellij terminal`). It has run natively on Windows since 0.44 (2026-03-23), and the current release is 0.46.1 (2026-11-24); see [Sources](#sources). Zellij's docs describe Detach as leaving the session "running in the background", and their list of Windows differences names no exception. Session resurrection is a separate feature: after a session has ended, it rebuilds the layout and re-runs each pane's command behind a "Press ENTER to run" prompt, which is different from returning to a process that kept running. Sessions also persist across Zellij upgrades while the IPC contract version is unchanged.

- **Works well:** native Windows shells keep running after you detach, so you are not limited to WSL. The browser client (since 0.43) reaches sessions from another device, and the inbox (since 0.46) shows which panes in which session need you.
- **Falls short:** remote hosts still need Zellij installed and managed by you. On Windows, panes use the ConPTY built into Windows, which does not pass through nested sessions, Sixel images, or color queries unless you add a newer `conpty.dll`. SSH port forwarding and drag-and-drop file upload are not documented in the sources checked.

## A terminal with a session server (BeagleTerm)

BeagleTerm puts the tmux client-server model inside a desktop terminal. A session server owns your local, `/wsl`, and `/workspace` terminals, agent chats, desktop layouts, and command history, and the window only attaches and detaches. Raw `/ssh` and `/docker` commands run an `ssh` or `docker exec` client on the current tab's host. They survive window close but deploy no session server at the destination. The terminal ends when the client exits or the session server running it stops.

- **Local Windows and Linux sessions:** close the window or press `Ctrl+W` on a tab to detach it; work keeps running and detached tabs return from the sidebar's **Closed here** list.
- **WSL and SSH hosts without installing anything yourself:** `/wsl` and `/workspace user@host` deploy BeagleTerm's session server on first connect. The host must run Linux x64.
- **Screen repaint on reattach:** the server runs a terminal emulator per PTY, so `htop`, `vim`, and any Sixel or iTerm2 inline image still on screen come back as they were.
- **Ports and files on SSH workspaces:** the session server notices new listening TCP ports and offers them in the Ports drawer, and dropping files on the terminal uploads them over the connection.
- **Agent Inbox:** each terminal reports an activity state (`disconnected`, `needs-input`, `stalled`, `working`, `ready`) to the dock and Inbox.

See [Session persistence](../../guide/features/persistence/) and [Remoting to WSL and SSH](../../guide/features/remoting/) for details.

## Using tmux inside BeagleTerm

You can keep using tmux beside BeagleTerm, and tools that drive tmux work without extra setup:

- **Real tmux on a host:** `/ssh user@host` opens a raw SSH terminal where you attach to tmux as usual. Inside a BeagleTerm terminal, bare `tmux`, `tmux new-session` without `-d`, `tmux attach`, and `-L`/`-S` targeting another server pass through to a real `tmux` binary when installed.
- **Built-in tmux for agent teams:** every terminal in an installed BeagleTerm sets `TMUX` and `TMUX_PANE` and puts a tmux shim first on `PATH`. It answers the commands agent tools rely on, such as `split-window`, `new-window`, `send-keys`, `capture-pane`, `list-panes`, `select-layout`, `resize-pane`, and `kill-pane`. The [`bctl tmux` reference](../../guide/reference/bctl/#tmux) lists the rest.
- **Panes become tiles:** Claude Code agent teams and other tmux-driving tools open teammates as visible tiles (up to 12 tiled panes per desktop; more become taskbar tabs), and new windows open as desktops. Set `BEAGLE_FAKE_TMUX=off` to opt out.

See [Coding agents](../../guide/features/coding-agents/) and [`bctl tmux`](../../guide/reference/bctl/#tmux).

## Which to choose

- **Pick tmux inside WSL** if all your work already lives in WSL and Linux SSH hosts, you already know tmux, and you do not want a new desktop terminal.
- **Pick Zellij** if you want one multiplexer on native Windows, Linux, and macOS, a browser client, and either your current terminal emulator or Zellij's own desktop terminal, and you are comfortable installing Zellij on each host.
- **Pick BeagleTerm** if you want native Windows, WSL, and Linux x64 SSH sessions that persist with nothing to install on the host yourself, SSH ports offered for forwarding when they start listening, and agent chats whose transcripts stay on disk across a server restart.

For a deeper comparison with tmux and Zellij, see [BeagleTerm vs tmux and Zellij](../../compare/tmux-zellij/). For mosh and other remote tools, see [Multiplexers and remote tools](../../compare/multiplexers/).

## Sources

Competitor facts on this page were checked on the dates below. Check upstream release notes before deciding:

- **tmux 3.8a** (released 2026-12-09): [release notes](https://github.com/tmux/tmux/releases/tag/3.8a) and the [README platform list](https://github.com/tmux/tmux/blob/3.8a/README), checked 2026-12-12.
- **Zellij 0.46.1** (released 2026-11-24): [release notes](https://github.com/zellij-org/zellij/releases/tag/v0.46.1), checked 2026-12-12. Native Windows support arrived in [0.44.0](https://github.com/zellij-org/zellij/releases/tag/v0.44.0) (2026-03-23), the browser client in [0.43.0](https://github.com/zellij-org/zellij/releases/tag/v0.43.0) (2025-08-05), and the inbox and desktop terminal in [0.46.0](https://github.com/zellij-org/zellij/releases/tag/v0.46.0) (2026-11-11).
- **Zellij detach, Windows differences, upgrades, and session resurrection:** the [Zellij FAQ](https://zellij.dev/documentation/faq), [documentation](https://zellij.dev/documentation/print.html), and [session resurrection](https://zellij.dev/documentation/session-resurrection.html) pages, which carry no date, checked 2026-12-12.
- For mosh and other remote tools, see [Multiplexers and remote tools](../../compare/multiplexers/), checked 2026-11-06.

## Limits

- Remote session-server hosts must be Linux x64. ARM64 Linux and macOS hosts are not supported for `/workspace`.
- Port forwarding applies to SSH workspace connections only, TCP only, and ends when the window closes.
- A machine reboot or a session server restart ends running processes. History, transcripts, and desktop layouts stay on disk. On Windows, applying an in-app update restarts the local session server.
- Read the full [BeagleTerm limitations](../../guide/reference/limitations/) page before depending on BeagleTerm.

To try BeagleTerm on Windows 11 x64 or Linux x64, follow [Install BeagleTerm](../../guide/install/).
