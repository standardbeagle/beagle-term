---
title: BeagleTerm vs herdr
description: "Compare herdr vs BeagleTerm as an open-source herdr alternative: live upgrades, Windows and WSL sessions, agent Inbox, phone access, and where herdr wins."
head:
  - tag: title
    content: "herdr vs BeagleTerm: a Windows-first herdr alternative"
---

herdr and BeagleTerm solve the same core problem: keeping shells and coding agents alive after you close the terminal window. Both are Apache-2.0. herdr ships as two product lines from the `herdrdev` organisation: the newer native **Herdr app** built on **herdr-core** (CLI: `hc`), and the **Herdr TUI** (`herdr`). BeagleTerm is a herdr alternative built first for Windows 11 and WSL. It deploys its session server automatically to Linux x64 WSL and SSH hosts, pairs agent status with an Inbox and an MCP server, and adds automatic SSH port forwarding and interactive object grids.

:::note[Choose herdr instead if...]
- You want free native phone apps on iPhone, iPad, or Android with no account and no Herdr server in between (Herdr mobile connects straight over SSH, or over Tailscale/VPN away from home). BeagleTerm's phone access runs in a phone browser against an optional web host (`beagle-web`) over your tailnet.
- Your daily desktop is a Mac: herdr-core (x86_64, aarch64) and the Herdr app (Apple silicon) ship for macOS today, while BeagleTerm on macOS is an untested preview with no archive in the current beta.
- You want a terminal multiplexer TUI inside your existing terminal emulator (Herdr TUI), static Linux core builds, or package-manager installs (`brew`, `mise`, Nix for the TUI; a Homebrew cask is mentioned for the app).
- You want an agent-to-agent CLI backed by an OpenRPC schema (`hc schema`), a plugin marketplace, and a funded team (Y Combinator and a $6M seed) shipping fast (14 tagged `herdr-core` releases between 2026-10-23 and 2026-12-01).
- You want a live upgrade with a longer track record: herdr shipped an opt-in live handoff in TUI v0.6.3 (2026-05-27), and `hc update` has kept terminals alive by default since herdr-core's first public releases (0.1.10, 2026-10-23). BeagleTerm's live upgrade arrived in v1.2.0-beta.1 (2026-12-11).
:::

**As of 2026-12-12.** Versions checked from herdr.dev and the `herdrdev` GitHub repositories: Herdr app `0.1.21` (2026-12-08), `herdr-core` `0.1.23` (2026-12-01), and Herdr TUI `v0.9.5` (2026-10-14; a pre-release `preview-2026-12-05-47171967debc` shipped on 2026-12-05 with no notes). BeagleTerm `v1.2.0-beta.1` (2026-12-11).

## How BeagleTerm compares as a herdr alternative

BeagleTerm's limits sit in the same table. "Not documented in the sources checked" means we could not verify a feature; herdr may still have it.

| Area | BeagleTerm | herdr (app 0.1.21 / core 0.1.23 / TUI v0.9.5) |
| --- | --- | --- |
| License, pricing, and accounts | Apache-2.0 (vendored `XTerm.NET` is MIT; patched `Photino.Native.dll` is Apache-2.0). Free, no BeagleTerm account, no cloud service. | Apache-2.0 across the app, `herdr-core`, and the TUI. Free, no account for the phone app ("no Herdr account and no server of ours in between"). herdr's blog names a "Herdr Cloud"; the sources checked do not document its scope or pricing. |
| Desktop client platforms | Windows 11 x64 (self-updating installer, portable zip); Linux x64 (archive, needs .NET 10 runtime and WebKitGTK 4.1, no self-update); macOS is an untested preview with no archive in the current beta. | Herdr app lists macOS (Apple silicon), Linux (x86_64, arm64), and Windows (x86_64). `herdr-core` runs on Linux and macOS (x86_64, aarch64) and Windows (x86_64; templates need `sh` on `PATH`); Linux builds are static. Herdr TUI runs in any terminal (Windows install marked beta). |
| Remote hosts and WSL | `/wsl` and `/workspace user@host` deploy the session server automatically to Linux x64 hosts only (ARM64 detected with no payload; no macOS hosts). Raw `/ssh` and `/docker` tabs have no session server. | `hc machine add` connects over SSH and `hc run --on <machine>` runs on any SSH-reachable server, VM, or cloud sandbox (Tailscale works; Vercel sandbox helper since 0.1.13). WSL: a Settings choice in Herdr app 0.1.19 (2026-12-03), or `hc machine add --via 'wsl.exe -d Ubuntu -e sh -c'` in `herdr-core` 0.1.20 (2026-11-10). |
| Closing the window | Running processes, desktop layout, history, and screen state (including Sixel and iTerm2 inline images while on screen) survive on the session server. | Running terminals stay alive in `herdr-core` when you quit, update, or crash the app. TUI normal detach keeps the server running. |
| Live server upgrade | Shipped on Linux (WSL and SSH hosts) in v1.2.0-beta.1 (2026-12-11, commit 2026-12-07): terminals carry over to the new session server with their processes running; agent chats and PowerShell consoles restart. Windows does not have live upgrade yet; an app update restarts the local session server. | Shipped first: opt-in `herdr update --handoff` in TUI v0.6.3 (2026-05-27, still experimental and opt-in for Herdr-updater installs only); default in `hc update` since `herdr-core`'s first public releases (0.1.10, 2026-10-23). Whether `hc update` keeps terminals running on Windows or package-manager installs is not documented in the sources checked. |
| Server stop or reboot | Processes end. Console history, layout, and transcripts stay on disk (never deleted by age or size; live file capped at 8 MB with older lines in `.archive`). Agent chats reopen read-only with Resume where supported. | Programs stop if the machine reboots or `herdr-core` stops. `herdr-core` 0.1.23 (2026-12-01) restarts programs that report a resume command via OSC 7577 (such as `pi`) in their folder. TUI v0.9.4 (2026-10-13) saves before a Mac restart or Windows shutdown; processes end and layouts return, with native agent session restore. |
| Coding-agent status and control | Reads OSC 7501, OSC 1337, and OSC 9/777; detects 13 agent CLIs automatically (plus approval prompts for Claude Code, Codex CLI, and Gemini CLI). One Inbox with question cards, dock cards with live miniatures, `/claude`, `/pilot`, and `/acp` chats, `beaglectl` CLI, `beaglectl mcp`, 15-skill plugin, and built-in tmux shim. | Reads OSC 7501 (working, done, waiting on you). App Priority view (waiting, just finished, working) and pinning (0.1.4, 2026-10-23). Agent-to-agent CLI (`hc run`, `ls`, `attach`, `wait`, `read`, `send`), `hc --skill`, OpenRPC `hc schema`, installable agent skill (0.1.13, 2026-10-29). TUI marks panes working, blocked, or idle, notifies on input, and exposes a CLI and socket API. |
| Phone access | Optional `beagle-web` host accessed in a phone browser over your Tailscale tailnet, paired by QR code, with per-device permissions (Inbox and agent terminals by default; opt-in full terminal, starting agents, and approving other clients with Face ID or a fingerprint). | Native iPhone, iPad, and Android apps on the App Store and Google Play. Free, no account, direct SSH to `herdr-core` (Tailscale or VPN away from home); type, paste a screenshot, or speak to an agent. |
| Ports, files, and shell output | Automatic SSH TCP port detection and forwarding (ends when window closes); drag-and-drop upload (`/upload` capped at 50 MiB, no SFTP browser, no directory download, no mounted share); PowerShell/PsBash interactive object grids and git panels. | Not documented in the sources checked. |
| Install, updates, and signing | Beta (v1.2.0-beta.1); Windows installer is not Authenticode-signed yet (SmartScreen warns; update feed is signed); not yet on winget; no self-update on Linux or macOS. | App 0.1.21 (2026-12-08) self-updates (Automatic, Notify only, or Off) and mentions a Homebrew cask. Core installs via curl or PowerShell script. TUI installs via curl, `brew`, `mise`, Nix, PowerShell, release binaries, or `cargo build`, with a plugin marketplace and app mods. Code signing is not documented in the sources checked. |

## What survives, and credit on live upgrades

Both tools separate the terminal window from the background process that owns your PTYs. Quit or crash either desktop app, and your shells and coding agents keep running.

herdr shipped live server upgrades first, about six months before BeagleTerm, and BeagleTerm's live-upgrade design doc names herdr's `hc update` as the bar to meet:

- **herdr:** Herdr TUI v0.6.3 (2026-05-27) added opt-in `herdr update --handoff`, a same-machine Unix handoff that is still experimental and is not available for Homebrew, `mise`, or Nix installs. Since `herdr-core`'s first public releases (0.1.10, 2026-10-23), `hc update` keeps running terminals alive by default. The sources checked do not say whether it does so on Windows or for package-manager installs.
- **BeagleTerm:** live upgrade shipped for Linux WSL and SSH hosts in v1.2.0-beta.1 (2026-12-11; commit 2026-12-07). Only terminals carry over: the new session server takes them over with their processes running, while agent chats and PowerShell consoles restart. On Windows, an app update still restarts the local session server and stops local processes. History, transcripts, and layouts stay on disk.

After a full machine reboot or a session server stop, live processes end in both tools:

- **herdr** restarts programs that report a resume command over OSC 7577 (such as `pi`) in their folder, since `herdr-core` 0.1.23. On Linux and macOS, processes detached with `nohup` or `setsid` survive closing their pane (since 0.1.19); on Windows, closing a terminal ends everything it started.
- **BeagleTerm** keeps console history, layouts, and transcripts on disk and never deletes them by age or size. Agent chats (`/claude`, `/pilot`, `/acp`) reopen read-only, with **Resume** where the provider supports it.

See [Persistence](../../guide/features/persistence/) for the full breakdown of what BeagleTerm keeps.

## Coding agents and automation

Both tools read **OSC 7501**, the Program Status Protocol Mitchell Hashimoto published on 2026-10-06, so coding agents can report whether they are working, waiting on you, or finished. The automation around it differs:

- **herdr** focuses on agents driving other agents across terminals: the `hc` CLI in the table above, an OpenRPC client API (`hc schema`), and an installable agent skill. The Herdr app adds a Priority view, pinned agents, and customisable layouts and mods (`"toast": "<mod>"` picks which mod shows notifications).
- **BeagleTerm** needs no OSC 7501 or hooks to follow an agent. On Windows and Linux hosts the session server recognizes 13 agent CLIs by process name (`claude`, `codex`, `gemini`, `agy`, `opencode`, `copilot`, `kimi`, `goose`, `aider`, `amp`, `crush`, `cursor-agent`, `qwen`) and reads approval prompts on screen for Claude Code, Codex CLI, and Gemini CLI. Their questions land in one Inbox, and the dock shows each agent's screen as a live miniature. Agents drive BeagleTerm through `beaglectl`, `beaglectl mcp`, the 15-skill agent plugin, or the built-in tmux shim, which opens Claude Code agent teams as real tiles.

<!-- SCREENSHOT: beagleterm-inbox-dock.png | BeagleTerm desktop showing local, WSL, and SSH agent sessions in the right-hand dock with live screen miniatures and an approval card in the Inbox -->

See [Coding agents](../../guide/features/coding-agents/) for hooks, chats, and the MCP plugin.

## Remote machines, WSL, and phone access

Both tools manage local, WSL, and remote SSH hosts in one window:

- **Remote setup:** herdr registers hosts with `hc machine add` and runs work there with `hc run --on <machine>`. On first connect, BeagleTerm's `/wsl` and `/workspace user@host` probe the host and upload the session server, and SSH workspaces add automatic port forwarding and drag-and-drop upload. herdr reaches more kinds of host: `herdr-core` runs on Linux, macOS, and Windows, while BeagleTerm's remote hosts must be Linux x64.
- **Phone access:** herdr wins here. It ships free native iPhone, iPad, and Android apps with no account, connecting straight to `herdr-core` over SSH (or Tailscale/VPN away from home), with typing, pasted screenshots, and voice input. BeagleTerm has no native mobile app; instead, its optional `beagle-web` host serves your agent Inbox and terminals to a phone browser over your Tailscale tailnet, paired by QR code with per-device permission toggles.

See [Remoting](../../guide/features/remoting/) and [Phone access](../../guide/features/phone-access/).

## Sources

Checked on 2026-12-12. herdr's own pages and changelogs:

- [herdr.dev](https://herdr.dev), [herdr-core](https://herdr.dev/core/) and [Herdr mobile](https://herdr.dev/mobile/)
- [Herdr app changelog](https://github.com/herdrdev/herdr-app/blob/master/CHANGELOG.md) (0.1.21, 2026-12-08)
- [herdr-core changelog](https://github.com/herdrdev/herdr-core/blob/master/CHANGELOG.md) (0.1.23, 2026-12-01; first public release 0.1.10, 2026-10-23)
- [Herdr TUI releases](https://github.com/herdrdev/herdr/releases) (v0.9.5, 2026-10-14; `--handoff` in v0.6.3, 2026-05-27) and [session state docs](https://herdr.dev/tui/docs/session-state/)

## Related pages

- [How BeagleTerm compares](../): overview of all comparisons.
- [BeagleTerm vs Rex](../rex/): comparing BeagleTerm with Superlogical's `libghostty` terminal.
- [BeagleTerm vs tmux and Zellij](../tmux-zellij/): host-installed multiplexers and BeagleTerm's built-in tmux shim.
- [Persistence](../../guide/features/persistence/): what survives closing the window, upgrading, or restarting the daemon.
- [Coding agents](../../guide/features/coding-agents/): `/claude`, `/pilot`, `/acp`, hooks, and `beaglectl mcp`.
- [Limitations](../../guide/reference/limitations/): full list of BeagleTerm's current limits.
- [Install](../../guide/install/): Windows installer, portable zip, and Linux archive.
