---
title: BeagleTerm vs herdr
description: "Compare herdr vs BeagleTerm as an open-source herdr alternative: live upgrades, Windows and WSL sessions, agent Inbox, phone access, and where herdr wins."
head:
  - tag: title
    content: "herdr vs BeagleTerm: a Windows-first herdr alternative"
---

herdr and BeagleTerm both keep your shells and coding agents running after you close the window, and both are Apache-2.0. Choose BeagleTerm as your herdr alternative if you work on Windows 11 or WSL and want one Inbox for agent questions, automatic session server deployment to Linux x64 hosts, and SSH port forwarding.

herdr has two product lines: the native **Herdr app**, built on the **herdr-core** runtime (CLI: `hc`), and the **Herdr TUI** (`herdr`), which runs inside your existing terminal.

:::note[Choose herdr instead if...]
- You want native phone apps: herdr has free iPhone, iPad, and Android apps that need no account.
- Your daily desktop is a Mac: herdr ships for macOS today, and BeagleTerm on macOS is an untested preview.
- You want a multiplexer inside the terminal you already use: that is the Herdr TUI.
- You want a live upgrade with a longer track record: herdr had an opt-in one about six months before BeagleTerm.
- You want remote hosts other than Linux x64: `herdr-core` also runs on macOS and Windows.
:::

**As of 2026-12-22.** Checked from herdr.dev and the `herdrdev` GitHub repositories: Herdr app 0.1.21 (2026-12-08), herdr-core 0.1.23 (2026-12-01), Herdr TUI v0.9.5 (2026-10-14). BeagleTerm v1.2.0-beta.2.

## How BeagleTerm compares as a herdr alternative

BeagleTerm's limits sit in the same table. "Not documented in the sources checked" means we could not verify a feature; herdr may still have it.

| Area | BeagleTerm v1.2.0-beta.2 | herdr (app 0.1.21, core 0.1.23, TUI v0.9.5) |
| --- | --- | --- |
| License and price | Apache-2.0, free, no account. | Apache-2.0, free, no account for the phone app. |
| Desktop clients | Windows 11 x64; Linux x64 archive; macOS untested preview. | Windows x64, Linux x64 and arm64, macOS on Apple silicon. |
| Remote hosts | Linux x64 WSL and SSH hosts; session server deployed for you. | Any SSH-reachable machine running `herdr-core` (Linux, macOS, Windows). |
| WSL | `/wsl` opens a persistent session in any Linux x64 distro. | App setting since 0.1.19, or `hc machine add --via 'wsl.exe …'`. |
| Closing the window | Processes, layout, history, and screen keep running. | Terminals keep running in `herdr-core`. |
| Live server upgrade | Linux hosts only, since December 2026; terminals keep running. | Opt-in TUI handoff since May 2026; `hc update` keeps terminals running by default. |
| Reboot or server stop | Processes end; history and transcripts stay on disk. | Processes end; programs that report a resume command restart. |
| Agent status | Recognizes 13 agent CLIs by process name, with no setup, and shows them working or quiet. Reads "needs you" from the screen for Claude Code, Codex CLI, and Gemini CLI; other agents report it over OSC 7501. | Reads OSC 7501, with no list of known agents; TUI marks panes working, blocked, or idle. |
| Agent questions | One Inbox with question cards, plus the dock. | App Priority view: waiting, just finished, working. |
| Agent automation | `bctl`, MCP server, agent plugin, tmux shim. | `hc` CLI, OpenRPC schema, installable agent skill. |
| Phone | Phone browser over your tailnet, through an optional web host. | Native iPhone, iPad, and Android apps. |
| Ports and files | Automatic SSH port forwarding; drag-and-drop upload. | Files and Changes panels in the app, on remote machines too; pasted files are sent to the remote machine. Built-in port forwarding is not documented in the sources checked. |
| Install | Windows installer (self-updating, not yet Authenticode-signed) or portable zip; Linux archive. | curl, PowerShell, `brew`, `mise`, Nix, or `cargo`; the app self-updates. |

## What survives a close, an upgrade, and a reboot

Both tools separate the window from the background process that owns your terminals. Quit or crash either desktop app, and your shells and coding agents keep running. See [what BeagleTerm keeps across closes, upgrades, and restarts](../../guide/features/persistence/).

### Live upgrades: herdr shipped first

herdr upgraded a running server without ending its terminals before BeagleTerm did, in two steps:

- **Herdr TUI v0.6.3** (2026-05-27) added `herdr update --handoff`, which hands running terminals to the updated server. It is still experimental and opt-in, works on one Unix machine, and only for installs managed by Herdr's own updater, so Homebrew, `mise`, and Nix installs cannot use it.
- **herdr-core** documents that `hc update` keeps running terminals alive by default. The command dates from herdr-core's first public release window: 0.1.10 shipped on 2026-10-23, and 0.1.11 already fixed `hc update` on 2026-10-26. The changelog has no entry that marks when terminals first survived it. The sources checked do not say whether it keeps terminals running on Windows or for package-manager installs.

BeagleTerm's live upgrade shipped for Linux WSL and SSH hosts in v1.2.0-beta.1. The new session server takes over your terminals with their processes still running. Agent chats and PowerShell consoles restart. On Windows, an app update still restarts the local session server and ends local processes.

### Reboots and server stops

Live processes end in both tools when the machine reboots or the server stops.

- **herdr-core 0.1.23** restarts a program in its folder if the program reports how to resume itself (OSC 7577; `pi` does). On Linux and macOS, processes you detach with `nohup` or `setsid` survive closing their pane. On Windows, closing a terminal ends everything it started.
- **BeagleTerm** keeps console history, layouts, and transcripts on disk and never deletes them by age or size. Agent chats (`/claude`, `/acp`) reopen read-only, with **Resume** where the provider supports it.

## Coding agents and automation

Both tools read **OSC 7501**, the Program Status Protocol Mitchell Hashimoto published, so an agent can report whether it is working, waiting on you, or finished.

- **herdr** focuses on agents driving other agents. The `hc` CLI runs, lists, attaches to, waits on, reads, and sends to terminals, and `hc schema` prints the client API as OpenRPC. The Herdr app adds a Priority view and pinned agents.
- **BeagleTerm** also follows agents that do not use OSC 7501. The session server recognizes 13 agent CLIs by process name, including `claude`, `codex`, `gemini`, `agy`, and `opencode`, and shows whether each is working or quiet. It reads the approval prompts of Claude Code, Codex CLI, and Gemini CLI on screen; the other agents count as needing you only when they say so themselves, over OSC 7501 or through BeagleTerm's tools. Questions land in one Inbox, and the dock shows each agent's screen as a live miniature. Agents drive BeagleTerm through `bctl`, its MCP server (`bctl mcp`), the agent plugin, or the built-in tmux shim, which opens Claude Code agent teams as real tiles.

See [how BeagleTerm runs and tracks coding agents](../../guide/features/coding-agents/).

## Remote machines, WSL, and phone access

Both tools manage local, WSL, and SSH hosts in one window.

- **Remote setup.** herdr registers a host with `hc machine add` and runs work there with `hc run --on <machine>`. BeagleTerm's `/wsl` and `/workspace user@host` probe the host on first connect and upload the session server, so you install nothing in advance. SSH workspaces add automatic port forwarding and drag-and-drop upload (no size limit; up to 50 MiB per file with `/upload local-path`). herdr reaches more kinds of host: BeagleTerm's remote hosts must be Linux x64.
- **Phone access.** herdr wins here. Its native apps connect straight to `herdr-core` over SSH, using Tailscale or a VPN away from home, and you can type, paste a screenshot, or speak to an agent. BeagleTerm has no native mobile app. Its optional web host (`beagle-web`) serves your Inbox and terminals to a phone browser over your Tailscale tailnet, paired by QR code, with permissions set per device.

See [how BeagleTerm deploys to WSL and SSH hosts](../../guide/features/remoting/) and [how phone access works](../../guide/features/phone-access/).

## Sources

Checked on 2026-12-22:

- [herdr.dev](https://herdr.dev), [herdr-core](https://herdr.dev/core/) and [Herdr mobile](https://herdr.dev/mobile/)
- [Herdr app changelog](https://github.com/herdrdev/herdr-app/blob/master/CHANGELOG.md) and [herdr-core changelog](https://github.com/herdrdev/herdr-core/blob/master/CHANGELOG.md)
- [Herdr TUI releases](https://github.com/herdrdev/herdr/releases), including [v0.6.3](https://github.com/herdrdev/herdr/releases/tag/v0.6.3), and the [TUI session state docs](https://herdr.dev/tui/docs/session-state/)
- [herdr blog](https://herdr.dev/blog), including [Live updates without killing your terminal processes](https://herdr.dev/blog/live-updates-without-killing-your-terminal-processes/) (2026-05-27)
- Mitchell Hashimoto, [A Terminal Protocol for Program Status (OSC 7501)](https://mitchellh.com/writing) (2026-10-06)

## Related pages

- [How BeagleTerm compares](../): overview of all comparisons.
- [BeagleTerm vs Rex](../rex/): comparing BeagleTerm with Superlogical's `libghostty` terminal.
- [BeagleTerm vs tmux and Zellij](../tmux-zellij/): host-installed multiplexers and BeagleTerm's built-in tmux shim.
- [What BeagleTerm keeps](../../guide/features/persistence/): what survives closing the window, upgrading, or restarting the session server.
- [Coding agents in BeagleTerm](../../guide/features/coding-agents/): `/claude`, `/acp`, hooks, and `bctl mcp`.
- [BeagleTerm's current limits](../../guide/reference/limitations/): the full list.
- [Install BeagleTerm](../../guide/install/): Windows installer, portable zip, and Linux archive.
