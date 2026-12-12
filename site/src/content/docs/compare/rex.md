---
title: BeagleTerm vs Rex
description: "Compare the Rex terminal and BeagleTerm, an open-source alternative: libghostty rendering, Windows and Linux clients, live upgrades, WSL, iOS, where Rex wins."
head:
  - tag: title
    content: "Rex terminal vs BeagleTerm: an open-source alternative"
---

Rex is a client/server terminal from Superlogical, the company Mitchell Hashimoto (creator of Ghostty and a HashiCorp co-founder) announced on 2026-07-29. The team behind Ghostty builds it directly on `libghostty`. Hashimoto also published the OSC 7501 Program Status protocol (2026-10-06) that both Rex and BeagleTerm read. BeagleTerm is an open-source (Apache-2.0) Rex terminal alternative with public Windows 11 and Linux x64 builds today. It deploys its session server automatically to Linux x64 WSL and SSH hosts, where a session server upgrade keeps your terminals running.

:::note[Choose Rex instead if...]
- You want a native GPU-accelerated terminal built on `libghostty` (Metal shaders on Mac, with a software fallback on Windows) from the team behind Ghostty.
- You want a released native iPhone and iPad app (Rex for iOS 1.0.0 shipped 2026-12-03; 1.0.2 on 2026-12-11) with built-in Tailscale, SSH jump hosts and proxies, and Remote Control to open links on your phone.
- Your daily desktop is a Mac (Rex for Mac 1.0.1-preview.2, 2026-12-08), or you need servers on Mac, FreeBSD, or Windows. BeagleTerm on macOS is an untested preview with no archive in the current beta, and BeagleTerm remote hosts must be Linux x64.
- You need enterprise policy controls: Rex supports MDM device policy across Linux (`/etc/rex/device-policy.jsonc`), macOS configuration profiles, and the Windows registry, and documents no telemetry, no crash reporting of its own, and no account or license checks.
- You want Lua scripting (`rex do`), a Server API, or Undo Close (closed programs keep running up to 5 minutes in the Windows preview).
:::

**As of 2026-12-12.** Versions checked from superlogical.com/rex and mitchellh.com: Rex for Mac `1.0.1-preview.2` (2026-12-08), Rex for iOS `1.0.2` (2026-12-11), Rex for Windows `0.1.1-preview.55` alpha (2026-12-11), and Rex Server `1.0.2-preview.3` (2026-12-10). BeagleTerm `v1.2.0-beta.1` (2026-12-11).

## Rex terminal vs BeagleTerm side by side

BeagleTerm's limits sit in the same table. "Not documented in the sources checked" means we could not verify a feature; Rex may still have it.

| Area | BeagleTerm | Rex (Mac 1.0.1-preview.2 / iOS 1.0.2 / Win 0.1.1-preview.55 / Server 1.0.2-preview.3) |
| --- | --- | --- |
| License and pricing | Apache-2.0 open source (vendored `XTerm.NET` is MIT; patched `Photino.Native.dll` is Apache-2.0). Free. | License not stated in the sources checked; no public source repo found (EULA listed as "In progress"). Builds on MIT-licensed `libghostty` components and documents open protocols. Pricing not documented in the sources checked. |
| Accounts and telemetry | No account. BeagleTerm's own code contains no analytics or telemetry SDK calls; Windows update checks list GitHub releases (`BEAGLE_UPDATE=off` disables). Hosted PowerShell SDK pulls `Microsoft.ApplicationInsights` transitively (unverified whether it sends anything). | No telemetry, no crash reporting of its own, no account or license checks. Device pairing uses Rex's end-to-end encrypted relays (which see IPs, public keys, and traffic volume, not content). MDM device policy can disable Tailscale or all network access. |
| Windows client | Windows 11 x64 is the main client (per-user self-updating installer and portable zip; not Authenticode-signed yet so SmartScreen warns; not yet on winget). | Windows client is an alpha (`0.1.1-preview.55`, 2026-12-11) available to testers who enrol via Discord; no general-availability date documented. |
| Linux and Mac clients | Linux x64 archive ships today (needs .NET 10 runtime and WebKitGTK 4.1; no self-update). macOS is an untested preview with no archive in the current beta. | Rex for Mac (`1.0.1-preview.2`, 2026-12-08; no non-preview Mac 1.0 heading on the changelog). No Linux client yet ("on the way", no date). |
| Phone client | No native app. Optional `beagle-web` host accessed in a phone browser over your Tailscale tailnet, paired by QR code, with per-device permissions. | Released native iPhone and iPad app (`1.0.0` on 2026-12-03, `1.0.2` on 2026-12-11) with built-in Tailscale (no Tailscale app required), SSH jump hosts and SOCKS5/HTTP proxies, and Remote Control. Android is "on the way" with no date. |
| Renderer | Photino.NET desktop shell (system WebView; WebKitGTK 4.1 on Linux) with a Svelte 5 frontend and `xterm.js` for PTY terminals, backed by a server-side `XTerm.NET` emulator for reattach snapshots. Supports Sixel and iTerm2 inline images while on screen; discards OSC 52 clipboard writes. | Native app built on `libghostty` (`libghostty-vt` v1.1.0; `libghostty` 1.0 announced 2026-11-06) with a GPU renderer (Metal shaders on Mac; software-renderer fallback on Windows). |
| Persistence across window close | Session server owns every terminal, agent chat, layout, and history. Closing the window or detaching a tab leaves processes running; reattach paints the current screen. | Server keeps running when a client or window closes; sessions return as-is with full history and can be picked up from any device. |
| Server restart or upgrade | Live upgrade on Linux (WSL and SSH hosts, shipped v1.2.0-beta.1, 2026-12-11, commit 2026-12-07): terminals carry over to the new session server with their processes running; agent chats and PowerShell consoles restart. Windows has no live upgrade yet: an app update restarts the local session server and stops local processes. History, layout, and transcripts stay on disk, and agent chats reopen read-only with Resume where supported. | Sessions, tabs, and panes return, but programs are relaunched rather than preserved (via Program Resume Protocol, resume rules, or a shell in the last directory). Claude Code (with `rex skill setup` hook) and Pi (from 1.6.1) resume; Codex, OpenCode, Gemini CLI, Copilot CLI, and Crush do not resume yet. Shared-server upgrades end running programs; docs describe no live upgrade. |
| Remote hosts and WSL | Auto-deploys session server on first `/wsl` or `/workspace user@host` connect to Linux x64 hosts only (no ARM64, no macOS). Includes automatic SSH TCP port forwarding and drag-and-drop upload (`/upload` capped at 50 MiB, no SFTP browser or directory download). | Install Rex Server on each host: Mac, Linux (package repo or Nix), FreeBSD (`pkg`), or Windows (single-account service `RexServer-<SID>` or `--user`). Connects over Unix socket, SSH (`rex -S ssh://HOST`), or built-in Tailscale. Remote install to Windows over `ssh://` is not supported. WSL runs as tabs from the Windows server; a Rex server inside WSL is not documented in the sources checked. |
| Coding agents and automation | Reads OSC 7501, OSC 1337, OSC 9/777; detects 13 agent CLIs automatically (plus approval prompts for Claude Code, Codex CLI, Gemini CLI). One Inbox with question cards, dock miniatures, `/claude`, `/pilot`, `/acp` chats, `beaglectl`, `beaglectl mcp`, 15-skill plugin, and tmux shim. | Authored OSC 7501 Program Status and Program Resume; supports OSC 9 / OSC 777 notifications, Activity view, unread badges, CLI (`rex run`, `wait`, `capture`, `send`, `events`), Lua scripting (`rex do`), Server API, and built-in agent skill (`rex skill setup`) with hooks for Claude Code and Codex. |

## Persistence: live upgrades versus relaunch and resume

Closing the window ends nothing in either terminal. The difference is what happens when the server itself restarts or upgrades:

- **Rex** saves a session snapshot (since Server 1.0.0, 2026-12-03). After a server restart, update, or reboot, sessions, tabs, and panes come back, but programs are **relaunched, not kept running**: through the Program Resume Protocol or a resume rule, or else as a fresh shell in the last folder. Claude Code (with the `rex skill setup` hook) and Pi (from 1.6.1) resume their conversations; Codex, OpenCode, Gemini CLI, Copilot CLI, and Crush do not yet. Upgrading ends every program on a shared server, and the docs describe no live upgrade. In the Windows preview, Undo Close keeps a closed pane or tab running for a configurable time, up to 5 minutes.
- **BeagleTerm** keeps terminals running through a session server upgrade on Linux WSL and SSH hosts (v1.2.0-beta.1, 2026-12-11). Only terminals carry over; agent chats and PowerShell consoles restart. herdr shipped live upgrade first (an opt-in handoff in TUI v0.6.3 on 2026-05-27, and the default in `hc update` from herdr-core 0.1.10 on 2026-10-23); see [BeagleTerm vs herdr](../herdr/). On Windows, an app update still restarts the local session server and stops local processes. After any restart, history, layouts, and transcripts stay on disk, and `/claude`, `/pilot`, and `/acp` chats reopen read-only, with **Resume** where the provider supports it.

See [Persistence](../../guide/features/persistence/).

## Remote hosts, WSL, and phone access

- **Deploying to WSL and SSH hosts:** BeagleTerm needs nothing installed in advance on a Linux x64 WSL distro or SSH host. On first connect, `/wsl` or `/workspace user@host` uploads the session server, and SSH workspaces add automatic port forwarding and drag-and-drop upload. Rex installs Rex Server on each machine (`rex server install`, package repos, Nix, FreeBSD `pkg`, or a Windows Service) and covers Mac, FreeBSD, and Windows servers as well as Linux. On Windows, Rex opens WSL as tabs from the Windows server.
- **Phone access:** Rex ships a released native iPhone and iPad app (`1.0.0` on 2026-12-03, `1.0.2` on 2026-12-11) that joins your tailnet without the Tailscale app, supports SSH jump hosts and proxies, and opens the same sessions as your desktop. BeagleTerm has no native mobile app; its optional `beagle-web` host runs over your Tailscale tailnet and opens your agent Inbox and terminals in a phone browser, with QR pairing and per-device permissions.

<!-- SCREENSHOT: beagleterm-wsl-ssh-ports.png | BeagleTerm on Windows 11 showing a WSL tab, an SSH workspace tab with automatic port forwarding open in the Ports drawer, and the session dock -->

See [Remoting](../../guide/features/remoting/) and [Phone access](../../guide/features/phone-access/).

## Rendering, platforms, and coding agents

- **Rendering and desktop footprint:** Rex is a native app built around `libghostty` with GPU rendering (Metal on Mac, software fallback on Windows). BeagleTerm renders its UI in a Photino.NET system WebView (Svelte 5 and `xterm.js`), trading native GPU rendering for embedded interactive widgets such as PowerShell/PsBash object grids, git panels, and live screen miniatures in the dock.
- **Desktop availability today:** On Windows 11 x64 or Linux x64, BeagleTerm has public builds, while Rex's Windows client is an alpha for enrolled testers and its Linux client is not out yet. On a Mac it is the reverse: Rex ships previews, and BeagleTerm's macOS build is an untested preview with no archive.
- **Coding agents:** Both read Hashimoto's OSC 7501 Program Status protocol and OSC 9 / OSC 777 notifications, and the table above lists what each adds. Rex's `rex skill setup` installs a skill and a hook for Claude Code and Codex, and only the skill for OpenCode and Pi. BeagleTerm needs no setup to follow 13 agent CLIs on Windows and Linux hosts, and it collects their questions and the approval prompts of Claude Code, Codex CLI, and Gemini CLI in one Inbox.

See [Coding agents](../../guide/features/coding-agents/).

## Sources

Checked on 2026-12-12. Superlogical's own pages:

- [Rex](https://www.superlogical.com/rex), [Rex docs](https://www.superlogical.com/rex/docs) and [Rex changelog](https://www.superlogical.com/rex/changelog) (Mac 1.0.1-preview.2, 2026-12-08; iOS 1.0.2, 2026-12-11; Windows 0.1.1-preview.55, 2026-12-11; Server 1.0.2-preview.3, 2026-12-10)
- [Session restore](https://www.superlogical.com/rex/docs/features/session-restore.md), [installation](https://www.superlogical.com/rex/docs/installation.md), [Windows](https://www.superlogical.com/rex/docs/windows/running.md) and [privacy](https://www.superlogical.com/rex/docs/security/privacy.md) docs
- Mitchell Hashimoto, [Superlogical](https://mitchellh.com/writing/superlogical) (2026-07-29)

## Related pages

- [How BeagleTerm compares](../): overview of all comparisons.
- [BeagleTerm vs herdr](../herdr/): comparing BeagleTerm with an Apache-2.0 agent terminal runtime.
- [BeagleTerm vs tmux and Zellij](../tmux-zellij/): host-installed multiplexers and BeagleTerm's built-in tmux shim.
- [Other terminals](../terminals/): Windows Terminal, WezTerm, Ghostty, kitty, Alacritty, Warp, Wave Terminal, Tabby, and iTerm2.
- [Persistence](../../guide/features/persistence/): what survives closing the window, upgrading, or restarting the daemon.
- [Limitations](../../guide/reference/limitations/): full list of BeagleTerm's current limits.
- [Install](../../guide/install/): Windows installer, portable zip, and Linux archive.
