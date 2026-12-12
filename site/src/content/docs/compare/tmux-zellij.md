---
title: BeagleTerm vs tmux and Zellij
description: "BeagleTerm as a tmux alternative: compare it with tmux and Zellij on what survives, what you install on the host, and when tmux or Zellij is the better pick."
head:
  - tag: title
    content: BeagleTerm vs tmux and Zellij - tmux alternative for Windows
---

BeagleTerm is a tmux alternative for Windows 11 x64 and Linux x64. All three tools keep your sessions running when you close the window. With tmux or Zellij, you install a multiplexer on each host and keep your existing terminal. BeagleTerm is a desktop terminal with the session server built in, and it deploys that server to Linux x64 WSL and SSH hosts for you.

:::note[Choose tmux or Zellij instead if...]
- Your remote hosts are macOS or ARM Linux. BeagleTerm remote hosts must be Linux x64.
- Your daily machine is a Mac. BeagleTerm on macOS is an untested preview with no archive in the current beta.
- You want to keep your existing terminal emulator, dotfiles, or `mosh` workflow across roaming networks.
- You want a long-established multiplexer (tmux) or one with a browser client (Zellij), without adopting a new desktop app.
:::

**Last verified:** `2026-11-06` (`tmux` 3.8 and `Zellij` 0.45 from each project's documentation) and `2026-12-12` (tmux and Zellij host platforms, Zellij's Windows support, added in 0.44, and its browser client, from release notes). Re-checked quarterly. <!-- NEEDS SOURCE: upstream documentation and release-note URLs for tmux 3.8 and Zellij 0.44/0.45 (Windows support, browser client, session resurrection); reconcile Zellij 0.44 vs 0.45 version across sources -->

## Side-by-side comparison

BeagleTerm's limits are in the same table. For local Windows sessions, start with **Native Windows local sessions**. For SSH work, compare **Remote host platforms** and **Host setup**.

| Area | BeagleTerm | tmux (3.8) | Zellij (0.45) |
| --- | --- | --- | --- |
| What it is | Desktop terminal with a built-in session server | Terminal multiplexer that runs on the host; you attach from any terminal, locally or over SSH | Terminal multiplexer on the host with session resurrection and a browser client |
| Client platforms | Windows 11 x64 (self-updating installer, portable zip); Linux x64 (archive, needs .NET 10 runtime and WebKitGTK 4.1, no self-update); macOS is an untested preview with no archive in the current beta | Any terminal emulator, locally or over SSH | Any terminal emulator, locally or over SSH; native Windows support added in 0.44; browser client (`2026-12-12`) <!-- VERIFY: release that introduced the Zellij browser client --> |
| Remote host platforms | Linux x64 only (ARM64 detected, no payload; no macOS hosts) | Runs on macOS and ARM hosts as well as Linux x64 (`2026-12-12`) | Linux, macOS, and ARM hosts (`2026-12-12`) |
| Host setup | `/wsl` and `/workspace user@host` upload the session server to `~/.beagle-term`; you install neither .NET nor a multiplexer yourself | You install and update tmux on each host | You install and update Zellij on each host |
| Closing the window | Running processes, layout, history, and screen state (including Sixel and iTerm2 inline images while on screen) survive | Running processes and screen state survive on the host | Running processes and screen state survive on the host |
| Server or daemon restart | Processes stop; history, transcripts, and layout stay on disk (see [What survives](#what-survives)). On Linux, a live server upgrade keeps terminals running; a Windows app update restarts the local daemon | Not documented in the sources checked <!-- VERIFY: tmux behaviour when its server exits; no source in the compare research --> | Session resurrection re-runs commands rather than keeping the live process (`2026-11-06`) |
| Native Windows local sessions | Built-in local session server on Windows 11 x64 | Not documented in the sources checked <!-- VERIFY: tmux native Windows support; no source in the compare research --> | Native Windows support added in 0.44 (`2026-12-12`) |
| Ports and file transfer | SSH workspaces detect listening TCP ports and offer to forward them (forwarding stops when the window closes); drag-and-drop upload (`/upload` capped at 50 MiB, no SFTP browser, no directory download, no mounted share) | Not documented in the sources checked; pair with SSH `-L`, `scp`, or `sftp` | Not documented in the sources checked; pair with SSH `-L`, `scp`, or `sftp` |
| Network roaming | Reconnects to the daemon after drops; not `mosh` (no UDP roaming or input prediction) | Pair with `mosh` | Pair with `mosh` |
| Coding-agent visibility | Five terminal states (`disconnected`, `needs-input`, `stalled`, `working`, `ready`), permission-prompt detection, one Inbox, optional Tailscale phone client, and `beaglectl mcp` | Not documented in the sources checked | Not documented in the sources checked |
| Maturity and signing | Beta; Apache-2.0; Windows installer not Authenticode-signed yet (SmartScreen warns); not yet on winget | Signing and package managers not documented in the sources checked <!-- VERIFY: tmux signing and package-manager availability; no source in the compare research --> | Not documented in the sources checked <!-- VERIFY: Zellij release status and package-manager availability; no source in the compare research --> |

## What survives

BeagleTerm follows the tmux model: a session server owns every terminal, agent chat, desktop layout, and command history, and the window attaches and detaches.

- **Close the window or close a tab (`Ctrl+W`):** the process keeps running. Reopen BeagleTerm, or pick the tab from the sidebar's **Detached** list, and the session server repaints the current screen instead of replaying the whole output history.
- **Upgrade the session server on Linux:** the old server hands live terminals to the new one, so programs in them keep running. Agent chats (`/claude`, `/pilot`, `/acp`) and PowerShell consoles restart, and their transcripts stay.
- **Restart the daemon, or apply an app update on Windows (which restarts the local daemon):** that daemon's running processes end. History, transcripts, and layout stay on disk. Transcripts are never deleted by age or size; the live file is capped at 8 MB and older lines move to `.archive`. Agent chats reopen read-only. **Resume** continues the conversation where the provider supports it (Claude Code, GitHub Copilot, and ACP agents that advertise `loadSession`); otherwise **Start over** opens a new one. Zellij's session resurrection also loses the live process across a restart; it re-runs commands instead.

See [Session persistence](../../guide/features/persistence/) for the full breakdown.

## Host setup

With tmux or Zellij, you install the multiplexer on each WSL distro or SSH host before you start work.

With BeagleTerm, `/wsl` and `/workspace user@host` probe the host on first connect and upload the session server to `~/.beagle-term`:

- If the host already has the .NET 10 runtime (`dotnet --list-runtimes` shows `Microsoft.NETCore.App 10`), BeagleTerm uploads the smaller framework-dependent payload.
- Otherwise, it uploads the self-contained payload, so you do not install .NET yourself.

Raw `/ssh user@host` and `/docker` tabs deploy no session server and have no persistence. See [Remoting](../../guide/features/remoting/).

## Using tmux inside BeagleTerm

You can still run real tmux on hosts that already use it:

- `/ssh user@host` opens a raw SSH terminal where you attach to tmux as usual.
- Inside a normal BeagleTerm terminal, bare `tmux`, `tmux attach`, an attached `tmux new-session`, and `tmux -L` or `tmux -S` pass through to a real `tmux` binary when one is installed. Sessions started that way are real tmux sessions, not BeagleTerm tiles.

## Built-in tmux commands for agent teams

Tools such as Claude Code agent teams expect a tmux pane to spawn teammates into. Inside a packaged BeagleTerm terminal, `TMUX` and `TMUX_PANE` are already set and a `tmux-shim/` directory sits first on `PATH`, backed by `beaglectl tmux`.

Supported commands open panes as visible BeagleTerm tiles (up to 12 tiled panes per desktop; extra panes become taskbar tabs) and tmux windows as BeagleTerm desktops. To turn the shim off for one terminal or command, set `BEAGLE_FAKE_TMUX=off`. Every release payload includes it, the WSL and SSH ones too.

- `split-window`, `new-window`, `new-session -d`, `rename-window`, `list-windows`
- `select-layout`, `select-pane`, `resize-pane`, `swap-pane`, `break-pane`, `join-pane` / `move-pane`
- `send-keys`, `capture-pane`, `list-panes`, `respawn-pane`, `kill-pane`, `display-message`, `show-options`, `has-session`, `wait-for`

Limits of the built-in tmux shim:

- It is not a full tmux replacement. Unsupported flags (such as custom layout strings, `select-pane -m/-M/-e/-d`, `resize-pane -M/-T`, `split-window -I`, and marked panes) return an error rather than being ignored.
- `kill-pane`, `respawn-pane -k`, and `join-pane` are scoped to the team's own session and cannot close another desktop's terminals or the session's leader pane.

## Related pages

- [How BeagleTerm compares](../): overview of all comparisons.
- [Multiplexers and remote tools](../multiplexers/): mosh, Eternal Terminal, VS Code Remote-SSH, and Termius.
- [Session persistence](../../guide/features/persistence/): what survives closing the window or restarting the daemon.
- [BeagleTerm limitations](../../guide/reference/limitations/): full list of current limits.
- [Install BeagleTerm](../../guide/install/): Windows installer, portable zip, and Linux archive.

If a fact on this page is out of date, use **Edit this page** below. <!-- NEEDS SOURCE: comparison-correction GitHub issue template URL -->
