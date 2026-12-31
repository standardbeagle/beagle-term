---
title: BeagleTerm vs tmux and Zellij
description: "BeagleTerm as a tmux alternative: compare it with tmux and Zellij on what survives, what you install on the host, and when tmux or Zellij is the better pick."
head:
  - tag: title
    content: BeagleTerm vs tmux and Zellij - tmux alternative for Windows
---

BeagleTerm, tmux, and Zellij all keep your programs running when you close the window, as long as the background process holding them stays up. With tmux or Zellij, you install a multiplexer on each host and attach from the terminal you already use. BeagleTerm is a desktop terminal for Windows 11 x64 and Linux x64 with that background process, the **session server**, built in. When you connect to a Linux x64 host with `/wsl` or `/workspace user@host`, BeagleTerm uploads the session server for you.

:::note[Choose tmux or Zellij instead if...]
- Your remote hosts run macOS or ARM64 Linux. BeagleTerm only puts its session server on Linux x64, though a plain `/ssh user@host` terminal still works there. tmux and Zellij run on macOS, Zellij ships ARM64 Linux builds, and tmux leaves CPU architectures to distro packages.
- Your daily machine is a Mac. BeagleTerm on macOS is an unsigned preview.
- You want to keep your existing terminal emulator, or pair with `mosh` when you switch networks.
- You want a long-established multiplexer like tmux, or one with native Windows support and a browser client like Zellij.
:::

To try BeagleTerm on a remote host, [install BeagleTerm](../../guide/install/) and type `/workspace user@host` in the command bar, or type `/ssh user@host` and `tmux attach` if tmux is already running there.

## What survives

In BeagleTerm, a session server owns local, `/wsl`, and `/workspace` sessions, so closing the window only detaches it:

- **Closing the window:** Everything keeps running.
- **Live upgrade:** When BeagleTerm connects to a host whose session server is older, it can hand the terminals to the new one while they run on Linux and Windows.
- **BeagleTerm's own in-app update on Windows:** In the current release, it stops the local session server, so local programs end. In the next beta, the server normally keeps running.
- **Planned server stop:** In both releases, shells reopen in their folders and chats that can resume open again. In the current release, builds, tests, and dev servers start again from the beginning. In the next beta, those builds, tests, and dev servers stay ended and offer **Run again**.
- **Reboot:** Running processes end. Only chats that can resume open again, and nothing is sent to them.

See [Session persistence](../../guide/features/persistence/) for everything else, including `/claude` and `/acp` upgrades, turning off automatic restarts (`BEAGLE_AUTO_RESTART=off`), and crash recovery.

**tmux** holds sessions in a server process on the host:

- **Closing the window or disconnecting:** Running processes and screen state survive on the host.
- **Server stop, upgrade, or reboot:** If a tmux server ends, its sessions are destroyed. The man page documents no built-in restore.

**Zellij** runs sessions on the host and saves layouts for recovery:

- **Closing the window:** Closing a window detaches by default and leaves the session running on the host.
- **Upgrade:** Sessions persist across upgrades while the internal protocol contract version hasn't changed.
- **Quit, crash, or reboot:** Running processes end. After a quit or crash, [session resurrection](https://zellij.dev/documentation/session-resurrection.html) rebuilds the layout and re-runs each pane's command behind a "Press ENTER to run" prompt.

## Side-by-side comparison

Survival across closes, upgrades, and reboots is under [What survives](#what-survives). Competitor versions, check dates, and links are in [Sources and dates](#sources-and-dates); "Not documented" means the sources checked didn't cover it.

| Area | BeagleTerm | tmux | Zellij |
| --- | --- | --- | --- |
| What it is | It's a desktop terminal with a built-in session server for terminals, coding-agent chats, layout, and command history. | It's a terminal multiplexer on the host, and you attach from any terminal emulator locally or over SSH. | It's a host multiplexer with session resurrection, a web client, a pane inbox, and its own desktop terminal. |
| Client platforms | BeagleTerm runs on Windows 11 x64 and Linux x64, with an unsigned macOS preview. See [Install](../../guide/install/) for package and update details. | You can attach from any terminal emulator, locally or over SSH. | You can attach from any terminal emulator or a browser with a mobile interface. It also ships `zellij terminal` on macOS, Windows, and Linux GNU builds (not musl). |
| Remote host platforms | The session server runs on Linux x64 only, and ARM64 hosts are refused. Plain `/ssh user@host` terminals still work on ARM64 and macOS hosts. | tmux supports OpenBSD, FreeBSD, NetBSD, Linux, macOS, and Solaris. It ships as source, so distro packages decide CPU architectures. | Zellij publishes Linux and macOS builds for x86_64 and aarch64, plus native Windows builds for x86_64. |
| Host setup | Nothing needs installing on the host: `/wsl` and `/workspace user@host` upload the session server automatically. See [Host setup](#host-setup). | You install and update tmux on each host. | You install and update Zellij on each host. |
| Native Windows local sessions | BeagleTerm runs its local session server natively on Windows 11 x64. | Windows isn't in tmux's supported platforms, so Windows users run tmux in WSL instead. | Zellij runs natively on Windows. With Windows's built-in ConPTY, nested sessions, Sixel inline images, and color queries don't work until you install a newer `conpty.dll`. |
| Ports and file transfer | SSH workspaces detect listening TCP ports and offer to forward them, and drag-and-drop uploads and downloads have no size limit. Forwarded ports end with the window, and a port you forwarded by hand or marked **Always** is forwarded again when BeagleTerm detects it again. | The man page documents neither feature. Pair tmux with SSH `-L`, `scp`, or `sftp`. | Not documented. Pair Zellij with SSH `-L`, `scp`, or `sftp`. |
| Network roaming | Sessions stay alive on the host when a connection drops. BeagleTerm isn't `mosh`, so there's no UDP roaming or predictive local echo. | Pair tmux with `mosh` for roaming across networks. | Pair Zellij with `mosh`. You can also attach over HTTPS to a Zellij web server from a browser, phone, or `zellij terminal <URL>`, with support for read-only tokens. |
| Coding-agent visibility | Terminals show five states: `disconnected`, `needs-input`, `stalled`, `working`, and `ready`. Approval prompts from Claude Code, Codex CLI, and Gemini CLI appear in the beta Inbox, and you can check them from a phone over Tailscale; the project runs no relay server. | tmux offers window alerts for bell, activity, and silence through `monitor-bell`, `monitor-activity`, and `monitor-silence`. The man page documents no agent states. | Zellij includes an inbox of panes that need attention across sessions, with status reported by Claude Code, Codex CLI, GitHub Copilot CLI, and others. |
| Maturity and signing | BeagleTerm is beta software under Apache-2.0 and isn't on winget yet. Its Windows installer isn't Authenticode-signed, so SmartScreen can warn. | tmux ships a source tarball with a GitHub SHA-256 digest and no attached signature file. Major Linux distros, Homebrew, and MacPorts package it. | Zellij ships stable GitHub releases with `.sha256sum` files and no code-signing statement. Community packages are available on winget, Cargo, and Linux distros. |

:::note[Background Claude checks]
By default, where `claude` is installed, BeagleTerm sends text from quiet agent terminals and from waiting `/claude` messages to Claude on your account, using some of its quota. See [Privacy](../../privacy/#background-claude-checks).
:::

## Host setup

When you connect to a Linux x64 host with `/wsl` or `/workspace user@host`, BeagleTerm probes the host and uploads the session server to `~/.beagle-term`:

- If `dotnet --list-runtimes` shows `Microsoft.NETCore.App 10`, BeagleTerm uploads the smaller build that uses the host's .NET 10 runtime.
- Otherwise it uploads a self-contained build, so you don't install .NET yourself.

Raw `/ssh user@host` and `/docker` commands run an ordinary `ssh` or `docker exec` client inside your current tab's session server and install nothing at the destination. That terminal survives closing the window, then ends when the client exits or that session server stops. See [Remoting](../../guide/features/remoting/) for remote connection options.

## Using tmux inside BeagleTerm

You can keep using real tmux on hosts that already run it:

- `/ssh user@host` opens a raw SSH terminal where you attach to tmux as usual.
- Inside a BeagleTerm terminal, bare `tmux`, `tmux attach`, and `tmux new-session` without `-d` skip the [built-in tmux shim](#built-in-tmux-commands-for-agent-teams) and run a real `tmux` binary when installed. So do `tmux -L` and `tmux -S` when they name another server's socket; sessions started that way are real tmux sessions, not BeagleTerm's side-by-side tiles.

## Built-in tmux commands for agent teams

Tools such as Claude Code agent teams run a lead agent that spawns teammates into tmux panes. Inside a packaged BeagleTerm terminal, `TMUX` and `TMUX_PANE` are already set. A `tmux-shim/` directory sits first on `PATH`, backed by `bctl tmux`, and translates supported tmux commands into BeagleTerm layout actions.

Supported commands open tmux panes as visible **tiles** arranged side by side in the current **desktop** (sidebar tab), and tmux windows as separate desktops. A desktop holds up to 12 tiled panes, and extra panes open as taskbar tabs. To turn the shim off for one terminal or command, set `BEAGLE_FAKE_TMUX=off`. Every release payload includes the shim, including the WSL and SSH payloads.

- **Sessions and windows:** `new-session -d`, `has-session`, `new-window`, `rename-window`, `list-windows`
- **Panes and layout:** `split-window`, `select-layout`, `select-pane`, `resize-pane`, `swap-pane`, `break-pane`, `join-pane` / `move-pane`, `list-panes`, `respawn-pane`, `kill-pane`
- **Input and state:** `send-keys`, `capture-pane`, `display-message`, `show-options`, `wait-for`

Limits of the built-in tmux shim:

- It isn't a full tmux replacement, and tmux control mode is refused. Unsupported flags return an error instead of being ignored, including custom layout strings, `select-pane -m/-M/-e/-d`, `resize-pane -M/-T`, `split-window -I`, and marked panes.
- `kill-pane`, `respawn-pane -k`, and `join-pane` stay inside that team's session and can't close another desktop's terminals or the lead agent's pane.

## Sources and dates

- **tmux 3.8b**, released `2026-12-30`, checked `2026-12-31`: [release notes](https://github.com/tmux/tmux/releases/tag/3.8b), [README platform list](https://github.com/tmux/tmux/blob/3.8b/README), [man page](https://raw.githubusercontent.com/tmux/tmux/3.8b/tmux.1), and [Installing wiki](https://github.com/tmux/tmux/wiki/Installing).
- **Zellij 0.46.2**, released `2026-12-23`, checked `2026-12-31`: [release notes](https://github.com/zellij-org/zellij/releases/tag/v0.46.2), [FAQ](https://zellij.dev/documentation/faq), [session resurrection](https://zellij.dev/documentation/session-resurrection.html), [installation](https://zellij.dev/documentation/installation), [web client](https://zellij.dev/documentation/web-client.html), [documentation](https://zellij.dev/documentation/print.html), and [inbox announcement](https://zellij.dev/news/terminal-inbox-session-previews/). Feature milestones: browser client in [0.43.0](https://github.com/zellij-org/zellij/releases/tag/v0.43.0) on `2025-08-05`, native Windows in [0.44.0](https://github.com/zellij-org/zellij/releases/tag/v0.44.0) on `2026-03-23`, and inbox plus `zellij terminal` in [0.46.0](https://github.com/zellij-org/zellij/releases/tag/v0.46.0) on `2026-11-11`. Port forwarding and file transfer were checked `2026-11-06` and partly re-checked `2026-12-31`.
- **mosh 1.4.0**, checked `2026-12-31`: [mosh.org](https://mosh.org/).

If a fact on this page is out of date, use **Edit this page** below or [open an issue on GitHub](https://github.com/standardbeagle/beagle-term/issues).

## Related pages

- [How BeagleTerm compares](../): overview of all comparisons.
- [Multiplexers and remote tools](../multiplexers/): mosh, Eternal Terminal, VS Code Remote-SSH, and Termius.
- [Session persistence](../../guide/features/persistence/): what survives closing the window or restarting the session server.
- [BeagleTerm limitations](../../guide/reference/limitations/): full list of current limits.
- [Install BeagleTerm](../../guide/install/): Windows installer, portable zip, and Linux archive.
