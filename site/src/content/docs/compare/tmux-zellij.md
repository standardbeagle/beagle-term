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
- You want to keep your existing terminal emulator, or you need `mosh` in the current release. [Mosh terminals](https://github.com/standardbeagle/beagle-term/blob/main/docs/features/mosh.md) come in BeagleTerm's next beta (and can be built from source now).
- You want a long-established multiplexer like tmux, or Zellij's native Windows support, browser client with read-only tokens, HTTPS remote attach, KDL layout files, WebAssembly plugins, floating and stacked panes, or inbox with live previews.
:::

To try BeagleTerm on a remote host, [install BeagleTerm](../../guide/install/) and type `/workspace user@host` in the command bar, or type `/ssh user@host` and `tmux attach` if tmux is already running there.

## What survives

In BeagleTerm, a session server owns local, `/wsl`, and `/workspace` sessions, so closing the window only detaches it:

- **Closing the window:** Everything keeps running.
- **Live upgrade:** A live upgrade hands running terminals to the new session server on Linux and Windows, not macOS yet. On Windows, this is the local session server on your own PC.
- **BeagleTerm's own in-app update on Windows:** In v1.2.0-beta.3, the in-app Windows update doesn't use live upgrade and stops the local session server, so local programs end. In the next beta, the server normally keeps running.
- **Planned server stop:** In both releases, shells reopen in their folders and chats that can resume open again. In the current release, builds, tests, and dev servers start again from the beginning. In the next beta, those builds, tests, and dev servers stay ended and offer **Run again**.
- **Reboot:** Running processes end. Only chats that can resume open again, and nothing is sent to them.

See [Session persistence](../../guide/features/persistence/) for everything else, including `/claude` and `/acp` upgrades, turning off automatic restarts (`BEAGLE_AUTO_RESTART=off`), and crash recovery.

**tmux** holds sessions in a server process on the host:

- **Closing the window or disconnecting:** Running processes and screen state survive on the host.
- **Server stop, upgrade, or reboot:** If a tmux server ends, its sessions are destroyed. The man page documents no built-in restore.

**Zellij** runs sessions on the host and saves layouts for recovery:

- **Closing the window:** Closing a window detaches by default and leaves the session running on the host ([Zellij docs](https://zellij.dev/documentation/print.html), checked 2026-12-31).
- **Upgrade:** Sessions persist across upgrades while the internal protocol contract version hasn't changed ([upgrade FAQ](https://zellij.dev/documentation/faq#can-i-upgrade-zellij-without-losing-my-running-sessions), checked 2026-12-31).
- **Quit, crash, or reboot:** Running processes end. After a quit or crash, session resurrection rebuilds the layout and re-runs each pane's command behind a "Press ENTER to run" prompt ([session resurrection docs](https://zellij.dev/documentation/session-resurrection.html), checked 2026-12-31).

## Side-by-side comparison

Survival across closes, upgrades, and reboots is under [What survives](#what-survives). Each Zellij cell carries its source links and check date. Competitor versions, check dates, and links are also in [Sources and dates](#sources-and-dates); "Not documented" means the sources checked didn't cover it.

| Area | BeagleTerm | tmux | Zellij |
| --- | --- | --- | --- |
| What it is | It's a desktop terminal with a built-in session server for terminals, coding-agent chats, layout, and command history. | It's a terminal multiplexer on the host, and you attach from any terminal emulator locally or over SSH. | It's a host multiplexer with KDL layout files, WebAssembly plugins, floating and stacked panes, session resurrection, a web client, a pane inbox, and its own desktop terminal. ([features](https://zellij.dev/features/), [layouts](https://zellij.dev/documentation/creating-a-layout.html), [plugins](https://zellij.dev/documentation/plugins.html), [session resurrection](https://zellij.dev/documentation/session-resurrection.html), 2026-12-31) |
| Client platforms | BeagleTerm runs on Windows 11 x64 and Linux x64, with an unsigned macOS preview. See [Install](../../guide/install/) for package and update details. | You can attach from any terminal emulator, locally or over SSH. | You can attach from any terminal emulator or a browser (which switches to a mobile interface on phones). Its desktop app (`zellij terminal`) runs on Linux GNU builds (not musl), macOS, and Windows, adding a tray icon and desktop notifications. ([mobile web client](https://zellij.dev/documentation/web-client.html#mobile-support), [tray icon](https://zellij.dev/documentation/zellij-terminal.html#the-tray-icon), [desktop notifications](https://zellij.dev/documentation/zellij-terminal.html#desktop-notifications), [v0.46.2 release](https://github.com/zellij-org/zellij/releases/tag/v0.46.2), 2026-12-31) |
| Remote host platforms | The session server runs on Linux x64 only, and ARM64 hosts are refused. Plain `/ssh user@host` terminals still work on ARM64 and macOS hosts. | tmux supports OpenBSD, FreeBSD, NetBSD, Linux, macOS, and Solaris. It ships as source, so distro packages decide CPU architectures. | Zellij publishes Linux and macOS builds for x86_64 and aarch64, plus native Windows builds for x86_64. ([installation](https://zellij.dev/documentation/installation), [v0.46.2 release](https://github.com/zellij-org/zellij/releases/tag/v0.46.2), 2026-12-31) |
| Host setup | Nothing needs installing on the host: `/wsl` and `/workspace user@host` upload the session server automatically. See [Host setup](#host-setup). | You install and update tmux on each host. | You install and update Zellij on each host. ([installation](https://zellij.dev/documentation/installation), 2026-12-31) |
| Native Windows local sessions | BeagleTerm runs its local session server natively on Windows 11 x64. | Windows isn't in tmux's supported platforms, so Windows users run tmux in WSL instead. | Zellij runs natively on Windows. With Windows's built-in ConPTY, nested sessions, Sixel inline images, and color queries don't work until you install a newer `conpty.dll`. ([Windows FAQ](https://zellij.dev/documentation/faq#does-zellij-run-on-windows), 2026-12-31) |
| Ports and file transfer | SSH workspaces detect listening TCP ports and offer to forward them, and drag-and-drop uploads and downloads have no size limit. Forwarded ports end with the window, and a port you forwarded by hand or marked **Always** is forwarded again when BeagleTerm detects it again. | The man page documents neither feature. Pair tmux with SSH `-L`, `scp`, or `sftp`. | Not documented: Zellij's docs mention no port forwarding or `scp`/`sftp` file transfer. Pair Zellij with SSH `-L`, `scp`, or `sftp`. ([Zellij docs](https://zellij.dev/documentation/print.html), 2026-12-31) |
| Network roaming | In v1.2.0-beta.3, there's no Mosh: `/workspace user@host` reconnects after drops but doesn't roam like Mosh. [Mosh terminals](https://github.com/standardbeagle/beagle-term/blob/main/docs/features/mosh.md) (`mosh://user@host`, needing `mosh-server` 1.4 on the host) come in the next beta and can be built from source now; they survive sleep, network changes, and packet loss, and show typed letters before the host confirms them. | Pair tmux with `mosh` for roaming across networks. | Zellij's docs don't mention `mosh`; pairing with `mosh` is our suggestion. Over HTTPS (with a login token and a server certificate), you can attach from a browser, phone, another terminal (`zellij attach https://host:8082/session`), or `zellij terminal <url>`, and share read-only tokens so observers can view without typing. ([Zellij docs](https://zellij.dev/documentation/print.html), [remote attach](https://zellij.dev/documentation/web-client.html#remote-terminal-attach), [Zellij terminal attach](https://zellij.dev/documentation/web-client.html#attaching-from-the-zellij-terminal), [read-only tokens](https://zellij.dev/documentation/web-client.html#read-only-tokens), 2026-12-31) |
| Coding-agent visibility | Terminals show five states: `disconnected`, `needs-input`, `stalled`, `working`, and `ready`. Approval prompts from Claude Code, Codex CLI, and Gemini CLI appear in the beta Inbox, and you can check them from a phone over Tailscale; the project runs no relay server. | tmux offers window alerts for bell, activity, and silence through `monitor-bell`, `monitor-activity`, and `monitor-silence`. The man page documents no agent states. | Zellij includes an inbox across all running sessions with live pane previews you can type into without switching sessions, plus a desktop-app tray badge and notifications when something needs you, a command fails, or a long command finishes. Agents that report status include Claude Code, Codex CLI, GitHub Copilot CLI, and OpenCode. ([inbox](https://zellij.dev/documentation/inbox.html), [features](https://zellij.dev/features/), [tray icon](https://zellij.dev/documentation/zellij-terminal.html#the-tray-icon), [desktop notifications](https://zellij.dev/documentation/zellij-terminal.html#desktop-notifications), 2026-12-31) |
| Maturity and signing | BeagleTerm is beta software under Apache-2.0 and isn't on winget yet. Its Windows installer isn't Authenticode-signed, so SmartScreen can warn. | tmux ships a source tarball with a GitHub SHA-256 digest and no attached signature file. Major Linux distros, Homebrew, and MacPorts package it. | Zellij ships stable GitHub releases with `.sha256sum` files and no code-signing statement. Community packages are available on winget, Cargo, and Linux distros. ([v0.46.2 release](https://github.com/zellij-org/zellij/releases/tag/v0.46.2), [installation](https://zellij.dev/documentation/installation), 2026-12-31) |

## What Zellij has that BeagleTerm doesn't

Checked against Zellij 0.46.2 on 2026-12-31. For each feature below, BeagleTerm has no equal:

- **Attach from another terminal over HTTPS:** Zellij lets you attach to a remote session with `zellij attach https://host:8082/session` or open it in Zellij's own window with `zellij terminal <url>`, using a login token and a server certificate ([remote terminal attach](https://zellij.dev/documentation/web-client.html#remote-terminal-attach), [Zellij terminal attach](https://zellij.dev/documentation/web-client.html#attaching-from-the-zellij-terminal)).
- **Read-only access tokens:** Zellij can issue read-only tokens so observers can view a session without typing ([read-only tokens](https://zellij.dev/documentation/web-client.html#read-only-tokens)). In BeagleTerm, a paired phone can type into agents' terminals by default.
- **Tray icon with an inbox count:** Zellij's desktop app (Linux, macOS, Windows) shows a tray icon with a badge counting inbox items, and clicking it opens the inbox and session list ([tray icon](https://zellij.dev/documentation/zellij-terminal.html#the-tray-icon)). BeagleTerm's Windows tray icon only offers Show, Close all, and Exit.
- **Interactive inbox previews:** Zellij's inbox spans all running sessions with live pane previews you can type into without switching sessions ([inbox](https://zellij.dev/documentation/inbox.html), [features](https://zellij.dev/features/)). In BeagleTerm, an Inbox row opens the terminal instead.
- **Layout files:** Zellij defines panes, tabs, commands, and plugins in a KDL file you can keep in version control ([creating a layout](https://zellij.dev/documentation/creating-a-layout.html)).
- **WebAssembly plugins:** Zellij runs plugins compiled to WebAssembly from any language that targets it ([plugins](https://zellij.dev/documentation/plugins.html)).
- **Floating and stacked panes:** Zellij supports floating panes that can be pinned on top, as well as stacked panes ([features](https://zellij.dev/features/)).

BeagleTerm does have its own counterparts for a few other Zellij features. Where Zellij's desktop app sends [desktop notifications](https://zellij.dev/documentation/zellij-terminal.html#desktop-notifications) when something needs you, a command fails, or a long command finishes, BeagleTerm sends system notifications when the window is in the background. Where Zellij's web client switches to a [mobile interface](https://zellij.dev/documentation/web-client.html#mobile-support) on phones (with touch scroll, pane and tab pickers, and an on-screen keyboard), BeagleTerm has its [phone client](../../guide/features/phone-access/). And for scripting, Zellij's [`zellij events`](https://zellij.dev/documentation/zellij-events.html) (session changes as JSON lines), [`zellij subscribe`](https://zellij.dev/documentation/zellij-subscribe.html) (streaming a pane's rendered output), and [`zellij prompt`](https://zellij.dev/documentation/zellij-prompt.html) (asking the user in a popup and printing the answer) match BeagleTerm's `bctl events watch`, `bctl term watch`, and `bctl ask` in the [`bctl` reference](../../guide/reference/bctl/).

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
- **Zellij 0.46.2**, released `2026-12-23`, checked `2026-12-31`: [release notes](https://github.com/zellij-org/zellij/releases/tag/v0.46.2), [features](https://zellij.dev/features/), [FAQ](https://zellij.dev/documentation/faq), [session resurrection](https://zellij.dev/documentation/session-resurrection.html), [installation](https://zellij.dev/documentation/installation), [web client](https://zellij.dev/documentation/web-client.html), [tray icon](https://zellij.dev/documentation/zellij-terminal.html#the-tray-icon), [desktop notifications](https://zellij.dev/documentation/zellij-terminal.html#desktop-notifications), [inbox](https://zellij.dev/documentation/inbox.html), [creating a layout](https://zellij.dev/documentation/creating-a-layout.html), [plugins](https://zellij.dev/documentation/plugins.html), [`zellij events`](https://zellij.dev/documentation/zellij-events.html), [`zellij subscribe`](https://zellij.dev/documentation/zellij-subscribe.html), [`zellij prompt`](https://zellij.dev/documentation/zellij-prompt.html), [documentation](https://zellij.dev/documentation/print.html), and [inbox announcement](https://zellij.dev/news/terminal-inbox-session-previews/). Feature milestones: browser client in [0.43.0](https://github.com/zellij-org/zellij/releases/tag/v0.43.0) on `2025-08-05`, native Windows in [0.44.0](https://github.com/zellij-org/zellij/releases/tag/v0.44.0) on `2026-03-23`, and inbox plus `zellij terminal` in [0.46.0](https://github.com/zellij-org/zellij/releases/tag/v0.46.0) on `2026-11-11`. Port forwarding and file transfer were checked `2026-12-31` too.
- **mosh 1.4.0**, checked `2026-12-31`: [mosh.org](https://mosh.org/).

If a fact on this page is out of date, use **Edit this page** below or [open an issue on GitHub](https://github.com/standardbeagle/beagle-term/issues).

## Related pages

- [How BeagleTerm compares](../): overview of all comparisons.
- [Multiplexers and remote tools](../multiplexers/): mosh, Eternal Terminal, VS Code Remote-SSH, and Termius.
- [Session persistence](../../guide/features/persistence/): what survives closing the window or restarting the session server.
- [BeagleTerm limitations](../../guide/reference/limitations/): full list of current limits.
- [Install BeagleTerm](../../guide/install/): Windows installer, portable zip, and Linux archive.
