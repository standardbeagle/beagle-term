---
title: BeagleTerm vs tmux and Zellij
description: "BeagleTerm as a tmux alternative: compare it with tmux and Zellij on what survives, what you install on the host, and when tmux or Zellij is the better pick."
head:
  - tag: title
    content: BeagleTerm vs tmux and Zellij - tmux alternative for Windows
---

tmux and Zellij are terminal multiplexers you install on a host and attach to from any terminal. BeagleTerm is a tmux alternative for Windows and Linux: a desktop terminal with the same session-server model built in, which deploys its session server to WSL and SSH hosts for you. Use this page to pick between them.

:::note[Choose tmux or Zellij instead if...]
- Your remote hosts are macOS or ARM Linux. BeagleTerm remote hosts must be Linux x64.
- Your daily machine is a Mac. BeagleTerm on macOS is an untested preview with no archive in the current beta.
- You want to keep your existing terminal emulator, dotfiles, or `mosh` workflow across roaming networks.
- You want a multiplexer with twenty years in use (tmux) or a browser client (Zellij) without adopting a new desktop app.
:::

**Last verified:** `2026-11-06` (`tmux` 3.8, `Zellij` 0.45 from each project's documentation) and `2026-12-12` (`Zellij` 0.44 Windows support and browser client from release notes). Re-checked quarterly. <!-- NEEDS SOURCE: upstream documentation and release-note URLs for tmux 3.8 and Zellij 0.44/0.45 (Windows support, browser client, session resurrection); reconcile Zellij 0.44 vs 0.45 version across sources -->

## Side-by-side comparison

BeagleTerm's own limits appear in the same table as tmux and Zellij.

| Area | BeagleTerm | tmux (3.8) | Zellij (0.44 / 0.45) |
| --- | --- | --- | --- |
| What it is | Desktop terminal with a built-in session server | Terminal multiplexer on the host, attached by SSH from any terminal | Terminal multiplexer on the host with session resurrection and a browser client |
| Client platforms | Windows 11 x64 (self-updating installer, portable zip); Linux x64 (archive, needs .NET 10 runtime and WebKitGTK 4.1, no self-update); macOS is an untested preview with no archive in the current beta | Any terminal with SSH | Any terminal with SSH; added Windows support and a browser client in 2026 (`2026-12-12`) |
| Remote host platforms | Linux x64 only (ARM64 detected, no payload; no macOS hosts) | Runs on macOS and ARM hosts as well as Linux x64 (`2026-12-12`) | Linux, macOS, and ARM hosts (`2026-12-12`) |
| Host setup | Nothing to install on the host for the self-contained payload; `/wsl` and `/workspace user@host` upload the daemon to `~/.beagle-term` (uses smaller framework-dependent build if .NET 10 runtime is present) | You install and update tmux on each host | You install and update Zellij on each host |
| Closing the window | Running processes, layout, history, and screen state (including Sixel and iTerm2 inline images while on screen) survive | Running processes and screen state survive on the host | Running processes and screen state survive on the host |
| Server or daemon restart | Processes stop on daemon restart; console history, transcripts, and layout stay on disk, and agent chats offer Resume where the provider supports it. On Linux, live server upgrade hands terminals to the new server without stopping them. On Windows, an app update restarts the local daemon | Not covered in the sources checked <!-- VERIFY: tmux behaviour when its server exits; no source in the compare research --> | Session resurrection re-runs commands rather than keeping the live process (`2026-11-06`) |
| Native Windows local sessions | Built-in local session server on Windows 11 x64 | Not covered in the sources checked; tmux runs inside WSL <!-- VERIFY: tmux native Windows support; no source in the compare research --> | Added Windows support in 2026 (`2026-12-12`) |
| Ports and file transfer | Automatic TCP port detection and forwarding on SSH workspaces (stops when window closes); drag-and-drop upload (`/upload` capped at 50 MiB, no SFTP browser, no directory download, no mounted share) | Not documented in the sources checked; pair with SSH `-L`, `scp`, or `sftp` | Not documented in the sources checked; pair with SSH `-L`, `scp`, or `sftp` |
| Network roaming | Reconnects to the daemon after drops; not `mosh` (no UDP roaming or input prediction) | Pair with `mosh` over SSH | Pair with `mosh` over SSH |
| Coding-agent visibility | Five terminal states (`disconnected`, `needs-input`, `stalled`, `working`, `ready`), permission-prompt detection, one Inbox, optional Tailscale phone client, and `beaglectl mcp` | Not documented in the sources checked | Not documented in the sources checked |
| Distribution and signing | Beta; Apache-2.0; Windows installer not Authenticode-signed yet (SmartScreen warns); not yet on winget | Twenty years in use (`2026-12-12`) <!-- VERIFY: tmux signing and package-manager availability; no source in the compare research --> | Not covered in the sources checked <!-- VERIFY: Zellij release status and package-manager availability; no source in the compare research --> |

## What survives

BeagleTerm follows the tmux model: a session server owns every terminal, agent chat, desktop layout, and command history, and the window attaches and detaches.

- **Close the window or press `Ctrl+W`:** the process keeps running. Reattach paints the current screen from a server-side terminal emulator (50 redraw frames reattach in 81 bytes; 2,000 scrolling lines in 31 KB in project measurements) rather than replaying raw byte history.
- **Upgrade the session server on Linux:** the old server hands live terminals to the new one, so processes keep running.
- **Restart the daemon or update on Windows:** running processes end. History, transcripts (never deleted by age; live file capped at 8 MB with older lines moved to `.archive`), and layout stay on disk, and agent chats reopen read-only, with **Resume** where the provider supports it (Claude Code, GitHub Copilot, ACP agents that advertise `loadSession`) and a fresh restart otherwise. Zellij's session resurrection also loses the live process across a restart; it re-runs commands instead.

See [Persistence](../../guide/features/persistence/) for the full breakdown.

## Host setup

With tmux or Zellij, you install the multiplexer on each WSL distro or SSH host before you start work.

With BeagleTerm, `/wsl` and `/workspace user@host` probe the host on first connect and upload the session server to `~/.beagle-term`:

- If the host has a .NET 10 runtime, BeagleTerm uploads the smaller framework-dependent payload.
- Otherwise, it uploads the self-contained payload, which requires nothing installed on the host.

Raw `/ssh user@host` and `/docker` tabs deploy no session server and have no persistence. See [Remoting](../../guide/features/remoting/).

## Using tmux inside BeagleTerm

You can still run real tmux on hosts that already use it:

- `/ssh user@host` opens a raw SSH terminal where you attach to tmux as usual.
- Inside a normal BeagleTerm terminal, bare `tmux`, `tmux attach`, an attached `tmux new-session`, and `tmux -L` or `tmux -S` pass through to a real `tmux` binary when one is installed. Sessions started that way are real tmux sessions, not BeagleTerm tiles.

## Built-in tmux commands for agent teams

Tools such as Claude Code agent teams expect a tmux pane to spawn teammates into. Inside a packaged BeagleTerm terminal, `TMUX` and `TMUX_PANE` are already set and a `tmux-shim/` directory sits first on `PATH`, backed by `beaglectl tmux`.

Supported commands open panes as visible BeagleTerm tiles (up to 12 tiled panes per desktop; extra panes become taskbar tabs) and tmux windows as BeagleTerm desktops:

- `split-window`, `new-window`, `new-session -d`, `rename-window`, `list-windows`
- `select-layout`, `select-pane`, `resize-pane`, `swap-pane`, `break-pane`, `join-pane` / `move-pane`
- `send-keys`, `capture-pane`, `list-panes`, `respawn-pane`, `kill-pane`, `display-message`, `show-options`, `has-session`, `wait-for`

Limits of the built-in tmux shim:

- It is not a full tmux replacement. Unsupported flags (such as custom layout strings, `select-pane -m/-M/-e/-d`, `resize-pane -M/-T`, `split-window -I`, and marked panes) return an error rather than being ignored.
- `kill-pane`, `respawn-pane -k`, and `join-pane` are scoped to the team's own session and cannot close another desktop's terminals or the session's leader pane.
- Opt out per terminal or command with `BEAGLE_FAKE_TMUX=off`. Packaged builds (releases, `scripts/build.sh`, `tman publish-win`) include the shim in every payload; a plain debug build's WSL/SSH payloads do not.

## Related pages

- [How BeagleTerm compares](../): overview of all comparisons.
- [Multiplexers and remote tools](../multiplexers/): mosh, Eternal Terminal, VS Code Remote-SSH, and Termius.
- [Persistence](../../guide/features/persistence/): what survives closing the window or restarting the daemon.
- [Limitations](../../guide/reference/limitations/): full list of current limits.
- [Install](../../guide/install/): Windows installer, portable zip, and Linux archive.

If a fact on this page is out of date, use **Edit this page** below. <!-- NEEDS SOURCE: comparison-correction GitHub issue template URL -->
