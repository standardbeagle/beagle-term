---
title: BeagleTerm vs herdr
description: "Compare herdr vs BeagleTerm as an open-source herdr alternative: live upgrades, Windows and WSL sessions, coding-agent tracking, phone access, and where herdr wins."
head:
  - tag: title
    content: "herdr vs BeagleTerm: a Windows-first herdr alternative"
---

herdr and BeagleTerm are both Apache-2.0 tools that keep your shells and coding agents running after you close the window. In BeagleTerm, a background **session server** owns your terminals, chats, layout, and command history, so the window just attaches and detaches. Choose BeagleTerm if you work on Windows 11 or WSL. It sets up its session server on Linux x64 hosts for you, tracks coding agents in the desktop window, and offers to forward SSH workspace ports.

herdr comes in two product lines. The **Herdr app** is a desktop window backed by the **herdr-core** runtime, which you can drive from the `hc` CLI. The **Herdr TUI** (`herdr`) runs inside your existing terminal. Pick herdr if you use macOS, want native phone apps or non-Linux remote hosts, or prefer working inside your existing terminal. BeagleTerm's current release is listed in [Sources](#sources); differences in the next beta are marked.

:::note[Choose herdr instead if...]
- You want native phone apps: herdr ships free iPhone, iPad, and Android apps that need no account.
- Your daily desktop is a Mac: herdr ships for macOS today, and BeagleTerm on macOS is an unsigned preview.
- You want a multiplexer inside your existing terminal: the Herdr TUI runs on Linux, macOS, and Windows natively.
- You want remote hosts beyond Linux x64: `herdr-core` runs on Linux, macOS, and Windows.
- You want git worktrees managed from the app, or workflows where agents start and supervise other agents.
- You want to try terminal handoff in your existing terminal: the Herdr TUI has offered experimental, opt-in `herdr update --handoff` since May 2026 (not for package-manager installs).
:::

## How BeagleTerm compares as a herdr alternative

Where a cell says "Not documented," the sources checked don't cover that behavior and herdr may still have it. Below, **OSC 7501** is an escape sequence a program prints to report its status, and **OSC 7577** reports a restart command.

| Area | BeagleTerm | herdr |
| --- | --- | --- |
| License and price | It's Apache-2.0, free, and needs no account. | It's Apache-2.0 and free, and the phone app needs no account. |
| Desktop clients | It runs on Windows 11 x64 and Linux x64, with a macOS unsigned preview. | The app runs on Windows x64, Linux x64 and arm64, and Apple silicon macOS (Intel builds from source). The TUI runs on Linux, macOS, and Windows natively. |
| Remote hosts | It deploys its session server automatically to Linux x64 WSL and SSH hosts. | It connects over SSH to any Linux, macOS, or Windows machine running `herdr-core`. |
| WSL | Typing `/wsl` in the command bar opens a persistent session in any Linux x64 distro. | The app added a WSL setting in 0.1.19, and `hc machine add --via 'wsl.exe ...'` works from the CLI. |
| Closing the window | Everything keeps running in the session server, including your layout and command history. | Terminals keep running in `herdr-core`. |
| Live server upgrade | On Linux and Windows, it can hand running terminals to a newer session server. In the current release, BeagleTerm's own in-app update on Windows stops the local session server; see [Live upgrades](#live-upgrades-herdr-shipped-first). | `hc update` keeps running terminals alive, and `herdr-core` lists Windows as supported with no exception. The TUI offers an opt-in handoff. |
| Planned server stop | Running programs end, then shells reopen in their folders and resumable chats and OSC 7577 programs restart. In the current release, builds, tests, and dev servers also start again; see [Reboots and server stops](#reboots-and-server-stops). | Running programs end, and programs that report an OSC 7577 restart command restart. |
| Host reboot | Running programs end. Only chats that can resume open again, and nothing is sent to them. | Running programs end. Whether OSC 7577 restart commands run after a reboot is not documented. |
| Agent status | It recognizes 13 agent CLIs by process, reads approval prompts for 3, and reads OSC 7501. Where `claude` is installed, default checks also use your Claude account and quota; see [Agent detection and status](#agent-detection-and-status). | `herdr-core` and the app read OSC 7501 only. The Herdr TUI recognizes 20+ agents by process and reads their screens. |
| Agent questions | Question cards appear in the Inbox (beta), and terminals you set aside stay in the dock. | The Herdr app shows agents in its Priority view. |
| Agent automation | Agents control panes through `bctl` (BeagleTerm's CLI), its MCP server, an agent plugin, or a built-in tmux shim. | Agents start and supervise child runs through `hc`, an API schema, and an installable agent skill. |
| Phone | A phone browser connects over your private Tailscale tailnet through the optional `beagle-web` host. | Free native iPhone, iPad, and Android apps connect without an account. |
| Ports and files | It detects SSH workspace ports and offers to forward them, and uploads dropped files over the same connection. | The app has Files, Changes, and git worktrees on remote machines, plus pasted file upload. Built-in port forwarding is not documented. |
| Install | See [Install BeagleTerm](../../guide/install/) for installers, archives, and prerequisites. | Install through Herdr's updater or a package manager; see [herdr.dev](https://herdr.dev). |

## What survives a close, an upgrade, and a reboot

Close the window of either tool, or have it crash, and everything keeps running in the background process that owns your terminals. In BeagleTerm, only **Close all** in the top-left `≡` menu stops local sessions and the session server.

### Live upgrades: herdr shipped first

- **Herdr TUI** has offered `herdr update --handoff` since May 2026 to pass running terminals to the new server. It's experimental and opt-in, and package-manager installs can't use it.
- **`herdr-core`** keeps running terminals alive during `hc update` because separate holder processes own them while the core updates. Its README lists Windows as supported with no exception, and `hc` prints update steps for package-manager installs.
- **BeagleTerm live upgrade:** When BeagleTerm connects to a host whose session server is older, it can hand the terminals to the new one while they run on Linux and Windows.
- **BeagleTerm's own in-app update on Windows:** In the current release, it stops the local session server, so local programs end. In the next beta, the server normally keeps running.

### Reboots and server stops

Live processes end in both tools when a host reboots or a server stops without a handover.

**herdr-core** restarts a program in its folder if it reports a restart command over OSC 7577. On Linux and macOS, processes you detach with `nohup` or `setsid` survive closing their pane. On Windows, closing a terminal ends everything it started.

**BeagleTerm** keeps command history, desktop layouts, and transcripts on disk:

- **Planned server stop:** Shells reopen in their folders and chats that can resume open again in both releases, along with programs registered with OSC 7577 or `bctl resume set -- <command>`. In the current release, builds, tests, and dev servers start again from the beginning. In the next beta, those stay ended and offer **Run again** instead (shells and chats still reopen).
- **Host reboot:** Only chats that can resume open again, and nothing is sent to them.

See [Persistence](../../guide/features/persistence/) for everything else that survives, including agent chats, command-bar commands, crash recovery, and how to turn automatic restarts off.

## Coding agents and automation

BeagleTerm, `herdr-core`, and the Herdr app read OSC 7501 status reports so a program can show whether it's working, waiting on you, or finished. The released Herdr TUI doesn't read OSC 7501 yet.

### Agent detection and status

**herdr** splits detection across its two lines. `herdr-core` relies on OSC 7501 and doesn't guess from screen text or recognize agent brands. The Herdr TUI recognizes agents including Claude Code, Codex, Copilot, Cursor, OpenCode, Gemini, and Antigravity by process and screen text, marking panes working, blocked, or idle. The Herdr app adds a Priority view and sends usage telemetry by default, though you can turn telemetry off.

**BeagleTerm** also follows agents that don't send OSC 7501. Its session server detects agent CLIs including `claude`, `codex`, `gemini`, `agy`, and `opencode`, showing each as working, stalled, ready, waiting for input, or disconnected. It reads approval prompts on screen for Claude Code, Codex CLI, and Gemini CLI; other agents report needing you over OSC 7501 or BeagleTerm's tools. Prompts collect in the **Inbox (beta)**, and terminals you set aside sit in the dock.

By default, where `claude` is installed, BeagleTerm sends text from quiet agent terminals and from waiting `/claude` messages to Claude on your account, using some of its quota. See [Background Claude checks](../../privacy/#background-claude-checks).

### Automation and extensions

**herdr** centers on agents running other agents, with parent and child runs, notes, and templates. The `hc` CLI drives terminals, `hc schema` prints an OpenRPC API, and `hc --skill` installs its agent skill. The Herdr app adds layouts and mods (which can open localhost links through your own SSH tunnel), and the Herdr TUI has a plugins marketplace.

**BeagleTerm** lets agents control it through `bctl`, its `bctl mcp` server, the agent plugin, or a built-in tmux shim. That shim intercepts tmux commands so Claude Code agent teams open as tiled panes inside your desktop. See [how BeagleTerm runs and tracks coding agents](../../guide/features/coding-agents/).

## Remote machines, WSL, and phone access

### Connecting to a host

**herdr** connects `herdr-core` to SSH-reachable Linux, macOS, and Windows machines, and also reaches WSL distros.

**BeagleTerm** handles Linux x64 hosts automatically. Typing `/wsl` or `/workspace user@host` (for remote SSH workspaces) probes the host on first connect and uploads the session server automatically. An ARM64 host is refused with "its processor (aarch64) cannot run the session server".

To reach ARM64 or other hosts without a session server, `/ssh user@host` and `/docker` run an ordinary client in a terminal on your current host's session server. Those terminals survive closing the window, though not a stop or reboot of your machine. See [how BeagleTerm deploys to WSL and SSH hosts](../../guide/features/remoting/).

### Ports and files

**herdr** adds Files and Changes panels on remote machines in the Herdr app, sends pasted files over, and lets you create, open, and remove git worktrees.

**BeagleTerm** detects TCP ports other than port 22 in an SSH workspace (not WSL) and offers to forward them. Forwarded ports end with the window. A port you forwarded by hand or marked **Always** is forwarded again when BeagleTerm detects it again. Drag-and-drop uploads use the same connection, with no size limit found in the code checked.

### Phone access

**herdr** wins here with its free native mobile apps.

**BeagleTerm** has no native mobile app. Its optional `beagle-web` host listens on `127.0.0.1` and serves your terminals and Inbox (beta) to a phone browser through `tailscale serve` over your private Tailscale tailnet. The project runs no relay server. See [how phone access works](../../guide/features/phone-access/).

## Sources

Checked on 2026-12-31 against BeagleTerm v1.2.0-beta.3 from 2026-12-25 and these herdr sources:

- [herdr.dev](https://herdr.dev), [herdr-core](https://herdr.dev/core/), and [Herdr mobile](https://herdr.dev/mobile/)
- [Herdr app repository](https://github.com/herdrdev/herdr-app), [changelog for 0.1.21 from 2026-12-08](https://github.com/herdrdev/herdr-app/blob/master/CHANGELOG.md), and [security docs](https://github.com/herdrdev/herdr-app/blob/master/docs/security.md)
- [herdr-core repository](https://github.com/herdrdev/herdr-core), [changelog for 0.1.23 from 2026-12-01](https://github.com/herdrdev/herdr-core/blob/master/CHANGELOG.md), and [machines docs](https://github.com/herdrdev/herdr-core/blob/master/docs/machines.md)
- [Herdr TUI repository](https://github.com/herdrdev/herdr), [releases](https://github.com/herdrdev/herdr/releases), [v0.6.3 release notes](https://github.com/herdrdev/herdr/releases/tag/v0.6.3), [v0.9.5 release notes from 2026-10-14](https://github.com/herdrdev/herdr/releases/tag/v0.9.5), and [released TUI OSC parser](https://github.com/herdrdev/herdr/blob/v0.9.5/src/pane/osc.rs)
- [TUI session state docs](https://herdr.dev/tui/docs/session-state/), [TUI agents docs](https://herdr.dev/tui/docs/agents/), and [TUI Windows docs](https://github.com/herdrdev/herdr/blob/master/docs/next/website/src/content/docs/windows-beta.mdx)
- [herdr blog](https://herdr.dev/blog), including [Live updates without killing your terminal processes](https://herdr.dev/blog/live-updates-without-killing-your-terminal-processes/)
- [Mitchell Hashimoto's writing on OSC 7501](https://mitchellh.com/writing)

## Related pages

- [How BeagleTerm compares](../): overview of all comparisons.
- [BeagleTerm vs Rex](../rex/): comparing BeagleTerm with Superlogical's `libghostty` terminal.
- [BeagleTerm vs tmux and Zellij](../tmux-zellij/): host-installed multiplexers and BeagleTerm's built-in tmux shim.
- [What BeagleTerm keeps](../../guide/features/persistence/): what survives closing the window, upgrading, or restarting the session server.
- [Coding agents in BeagleTerm](../../guide/features/coding-agents/): `/claude`, `/acp`, hooks, and `bctl mcp`.
- [BeagleTerm's current limits](../../guide/reference/limitations/): the full list.
- [Install BeagleTerm](../../guide/install/): Windows installer, portable zip, and Linux archive.
