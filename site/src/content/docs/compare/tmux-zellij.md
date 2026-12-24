---
title: BeagleTerm vs tmux and Zellij
description: "BeagleTerm as a tmux alternative: compare it with tmux and Zellij on what survives, what you install on the host, and when tmux or Zellij is the better pick."
head:
  - tag: title
    content: BeagleTerm vs tmux and Zellij - tmux alternative for Windows
---

BeagleTerm is a tmux alternative for Windows 11 x64 and Linux x64. BeagleTerm, tmux, and Zellij all keep programs running when you close the window, as long as the session server or multiplexer stays up (in BeagleTerm, raw `/ssh` and `/docker` commands run a client in the current tab's session server, so they survive window close but end when that client exits). With tmux or Zellij, you install a multiplexer on each host and can keep your existing terminal. BeagleTerm is a desktop terminal with the session server built in, and it deploys that server to Linux x64 WSL and SSH hosts for you.

:::note[Choose tmux or Zellij instead if...]
- Your remote hosts are macOS or ARM Linux. BeagleTerm remote hosts must be Linux x64; tmux and Zellij install on the host, so check their builds for your CPU.
- Your daily machine is a Mac. BeagleTerm on macOS is an untested preview with no archive in the current beta.
- You want to keep your existing terminal emulator, or use `mosh` when you switch networks.
- You want a long-established multiplexer (tmux), or one with native Windows support and a browser client (Zellij), in the terminal you already use.
:::

**Last verified** (re-checked quarterly):

- **Checked `2026-12-12`:** tmux 3.8a, released 2026-12-09 ([release notes](https://github.com/tmux/tmux/releases/tag/3.8a), [README platform list](https://github.com/tmux/tmux/blob/3.8a/README)); Zellij 0.46.1, released 2026-11-24 ([release notes](https://github.com/zellij-org/zellij/releases/tag/v0.46.1), [FAQ](https://zellij.dev/documentation/faq), [session resurrection](https://zellij.dev/documentation/session-resurrection.html)). Zellij's native Windows support came in [0.44.0](https://github.com/zellij-org/zellij/releases/tag/v0.44.0) (2026-03-23), its browser client in [0.43.0](https://github.com/zellij-org/zellij/releases/tag/v0.43.0) (2025-08-05), and its inbox and built-in desktop terminal in [0.46.0](https://github.com/zellij-org/zellij/releases/tag/v0.46.0) (2026-11-11).
- **Checked `2026-11-06`:** the remaining tmux and Zellij cells, from each project's documentation.

## Side-by-side comparison

BeagleTerm's limits sit in the same table as its strengths. For local Windows sessions, start with **Native Windows local sessions**. For SSH work, compare **Remote host platforms** and **Host setup**.

| Area | BeagleTerm | tmux (3.8a) | Zellij (0.46.1) |
| --- | --- | --- | --- |
| What it is | Desktop terminal with a built-in session server | Terminal multiplexer that runs on the host; you attach from any terminal, locally or over SSH | Terminal multiplexer on the host with session resurrection, a browser client, an inbox of panes that need you, and (since 0.46) its own desktop terminal |
| Client platforms | Windows 11 x64 (self-updating installer, portable zip); Linux x64 (archive, needs .NET 10 runtime and WebKitGTK 4.1, no self-update); macOS is an untested preview with no archive in the current beta | Any terminal emulator, locally or over SSH | Any terminal emulator, locally or over SSH; browser client since 0.43; built-in desktop terminal (`zellij terminal`) on Linux, macOS, and Windows since 0.46 (`2026-12-12`) |
| Remote host platforms | Linux x64 only (ARM64 detected, no payload; no macOS hosts) | Linux, macOS, the BSDs, and Solaris (`2026-12-12`); CPU architectures not checked | Linux, macOS, and native Windows (`2026-12-12`); CPU architectures not checked |
| Host setup | `/wsl` and `/workspace user@host` upload the session server to `~/.beagle-term`; you install neither .NET nor a multiplexer yourself | You install and update tmux on each host | You install and update Zellij on each host |
| Closing the window | In local, `/wsl`, and `/workspace` sessions, running processes, layout, history, and screen state (including Sixel and iTerm2 inline images while on screen) survive; raw `/ssh` and `/docker` clients run in the current tab's session server, so they survive window close too, but end when the client exits or that session server stops | Running processes and screen state survive on the host | Detach leaves the session running on the host; the docs list no Windows exception (`2026-12-12`) |
| Server restart or upgrade | Processes stop; history, transcripts, and layout stay on disk (see [What survives](#what-survives)). On Linux, a live server upgrade keeps terminals running; a Windows app update restarts the local session server | Not documented in the sources checked <!-- VERIFY: tmux behaviour when its server exits; no source in the compare research --> | Sessions persist across Zellij upgrades while the IPC contract version is unchanged. After a quit or crash, session resurrection rebuilds the layout and re-runs each pane's command behind a "Press ENTER to run" prompt; the live process is not kept (`2026-12-12`) |
| Native Windows local sessions | Built-in local session server on Windows 11 x64 | Windows is not in tmux's platform list (OpenBSD, FreeBSD, NetBSD, Linux, macOS, Solaris) (`2026-12-12`) | Native since 0.44; without a newer `conpty.dll`, nested sessions, Sixel images, and color queries do not work in panes (`2026-12-12`) |
| Ports and file transfer | SSH workspaces detect listening TCP ports and offer to forward them (forwarding stops when the window closes); drag-and-drop upload (`/upload` capped at 50 MiB, no SFTP browser, no directory download, no mounted share) | Not documented in the sources checked; pair with SSH `-L`, `scp`, or `sftp` | Not documented in the sources checked; pair with SSH `-L`, `scp`, or `sftp` |
| Network roaming | Reconnects to the session server after drops; not `mosh` (no UDP roaming or input prediction) | Pair with `mosh` | Pair with `mosh` |
| Coding-agent visibility | Five terminal states (`disconnected`, `needs-input`, `stalled`, `working`, `ready`), permission-prompt detection, one Inbox, optional Tailscale phone client, and `bctl mcp` | Not documented in the sources checked | An inbox of panes that need you across sessions (since 0.46), with status reported by Claude Code, Codex CLI, GitHub Copilot CLI, and others (`2026-12-12`) |
| Maturity and signing | Beta; Apache-2.0; Windows installer not Authenticode-signed yet (SmartScreen warns); not yet on winget | Signing and package managers not documented in the sources checked <!-- VERIFY: tmux signing and package-manager availability; no source in the compare research --> | Not documented in the sources checked <!-- VERIFY: Zellij release status and package-manager availability; no source in the compare research --> |

## What survives

BeagleTerm follows the tmux model: a session server owns every local, `/wsl`, and `/workspace` terminal, agent chat, desktop layout, and command history, and the window attaches and detaches. Raw `/ssh` and `/docker` commands run an `ssh` or `docker exec` client on the current tab's host. They survive window close but deploy no session server at the destination. The terminal ends when the client exits or the session server running it stops.

- **Close the window or close a tab (`Ctrl+W`):** the process keeps running. Reopen BeagleTerm, or pick the tab from the sidebar's **Closed here** list, and the session server repaints the current screen instead of replaying the whole output history.
- **Upgrade the session server on Linux:** the old server hands live terminals to the new one, so programs in them keep running. Agent chats (`/claude`, `/acp`) and PowerShell consoles restart, and their transcripts stay.
- **Restart the session server:** its running processes end. History, transcripts, and layout stay on disk. On Windows, an app update restarts the local session server.
- **Reopen an agent chat after a restart:** the transcript opens read-only. Choose **Resume** where the provider supports it (Claude Code, or an ACP agent that advertises `loadSession`), or **Start over** for a new conversation.
- **Transcripts:** never deleted by age or size. When the live file reaches 8 MB, older lines move to `.archive`.
- **Zellij, for comparison:** sessions persist across compatible Zellij upgrades; after a quit or crash, session resurrection re-runs commands rather than keeping the live process (`2026-12-12`).

See [Session persistence](../../guide/features/persistence/) for the full breakdown.

## Host setup

With tmux or Zellij, you install the multiplexer on each WSL distro or SSH host before you start work.

With BeagleTerm, `/wsl` and `/workspace user@host` probe the host on first connect and upload the session server to `~/.beagle-term`:

- If the host already has the .NET 10 runtime (`dotnet --list-runtimes` shows `Microsoft.NETCore.App 10`), BeagleTerm uploads the smaller framework-dependent payload.
- Otherwise, it uploads the self-contained payload, so you do not install .NET yourself.

Raw `/ssh user@host` and `/docker` commands run an `ssh` or `docker exec` client on the current tab's host. They survive window close but deploy no session server at the destination. The terminal ends when the client exits or the session server running it stops. See [Remoting](../../guide/features/remoting/).

## Using tmux inside BeagleTerm

You can still run real tmux on hosts that already use it:

- `/ssh user@host` opens a raw SSH terminal where you attach to tmux as usual.
- Inside a normal BeagleTerm terminal, bare `tmux`, `tmux attach`, an attached `tmux new-session`, and `tmux -L` or `tmux -S` skip BeagleTerm's built-in tmux shim (below) and pass through to a real `tmux` binary when one is installed. Sessions started that way are real tmux sessions, not BeagleTerm tiles.

## Built-in tmux commands for agent teams

Tools such as Claude Code agent teams expect a tmux pane to spawn teammates into. Inside a packaged BeagleTerm terminal, `TMUX` and `TMUX_PANE` are already set and a `tmux-shim/` directory sits first on `PATH`, backed by `bctl tmux`.

Supported commands open panes as visible BeagleTerm tiles (up to 12 tiled panes per desktop; extra panes become taskbar tabs) and tmux windows as BeagleTerm desktops. To turn the shim off for one terminal or command, set `BEAGLE_FAKE_TMUX=off`. Every release payload includes the shim, including the WSL and SSH payloads.

- **Sessions and windows:** `new-session -d`, `has-session`, `new-window`, `rename-window`, `list-windows`
- **Panes and layout:** `split-window`, `select-layout`, `select-pane`, `resize-pane`, `swap-pane`, `break-pane`, `join-pane` / `move-pane`, `list-panes`, `respawn-pane`, `kill-pane`
- **Input and state:** `send-keys`, `capture-pane`, `display-message`, `show-options`, `wait-for`

Limits of the built-in tmux shim:

- It is not a full tmux replacement. Unsupported flags (such as custom layout strings, `select-pane -m/-M/-e/-d`, `resize-pane -M/-T`, `split-window -I`, and marked panes) return an error rather than being ignored.
- `kill-pane`, `respawn-pane -k`, and `join-pane` are scoped to the team's own session and cannot close another desktop's terminals or the session's leader pane.

## Related pages

- [How BeagleTerm compares](../): overview of all comparisons.
- [Multiplexers and remote tools](../multiplexers/): mosh, Eternal Terminal, VS Code Remote-SSH, and Termius.
- [Session persistence](../../guide/features/persistence/): what survives closing the window or restarting the session server.
- [BeagleTerm limitations](../../guide/reference/limitations/): full list of current limits.
- [Install BeagleTerm](../../guide/install/): Windows installer, portable zip, and Linux archive.

If a fact on this page is out of date, use **Edit this page** below. <!-- NEEDS SOURCE: comparison-correction GitHub issue template URL -->
