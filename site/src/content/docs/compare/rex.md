---
title: BeagleTerm vs Rex
description: "Compare Rex terminal vs BeagleTerm, an open-source alternative: libghostty rendering, Windows and Linux clients, live upgrades, WSL, iOS, and where Rex wins."
head:
  - tag: title
    content: "Rex terminal vs BeagleTerm: an open-source alternative"
---

Rex and BeagleTerm both keep your shells and coding agents running after you close the window. BeagleTerm is an open-source (Apache-2.0) Rex terminal alternative with public Windows 11 and Linux x64 builds today. It deploys its session server to Linux x64 WSL and SSH hosts for you, and there your terminals keep running through a session server upgrade.

Rex comes from Superlogical, the company Ghostty creator Mitchell Hashimoto announced in July 2026. The Ghostty team builds Rex on `libghostty`.

:::note[Choose Rex instead if...]
- You want a native GPU-rendered terminal built on `libghostty` by the Ghostty team.
- You want a released native iPhone and iPad app: Rex for iOS reached 1.0.0 on 2026-12-03.
- Your daily desktop is a Mac: BeagleTerm on macOS is an untested preview.
- You need servers on Mac, FreeBSD, or Windows: BeagleTerm's remote hosts must be Linux x64.
- You need MDM device policy: Rex reads it on Linux, macOS, and Windows.
- You want Lua scripting: Rex has `rex do` and a Server API.
:::

**As of 2026-12-12.** Checked from superlogical.com/rex and mitchellh.com: Rex for Mac 1.0.1-preview.2 (2026-12-08), Rex for iOS 1.0.2 (2026-12-11), Rex for Windows 0.1.1-preview.55 alpha (2026-12-11), Rex Server 1.0.2-preview.3 (2026-12-10). BeagleTerm v1.2.0-beta.1 (2026-12-11).

## Rex terminal vs BeagleTerm side by side

BeagleTerm's limits sit in the same table. "Not documented in the sources checked" means we could not verify a feature; Rex may still have it.

| Area | BeagleTerm v1.2.0-beta.1 | Rex (versions above) |
| --- | --- | --- |
| License | Apache-2.0 open source. | Not stated in the sources checked; EULA "In progress"; no public source repo found. |
| Price | Free. | Not documented in the sources checked. |
| Accounts and telemetry | No account. No analytics in v1.2.0-beta.1; later releases have [usage statistics](../../privacy/#usage-statistics-are-off-until-you-say-yes) that are off unless you allow them. | No account, no telemetry, no crash reporting of its own. |
| Windows client | Main client: self-updating installer or portable zip. | Alpha for testers who enroll through Discord. |
| Linux client | Linux x64 archive. | None yet ("on the way"). |
| Mac client | Untested preview, no archive in the current release. | Preview builds. |
| Phone | Phone browser over your tailnet, through an optional web host. | Released native iPhone and iPad app; Android "on the way". |
| Renderer | System WebView with `xterm.js`. | Native app on `libghostty` with a GPU renderer. |
| Closing the window | Processes, layout, and history keep running. | Sessions keep running and return with full history. |
| Server upgrade | Linux hosts: terminals keep running. Windows: local processes end. | Shared servers: programs end, sessions restore. Account and personal servers switch when their sessions end. |
| Server restart or reboot | Processes end; history and transcripts stay on disk. | Programs relaunch; Claude Code and Pi resume their conversations. |
| Remote hosts | Linux x64 WSL and SSH hosts; deployed for you on first connect. | Rex Server installed on Mac, Linux, FreeBSD, or Windows. |
| WSL | Persistent sessions inside the distro. | WSL tabs from the Windows server. |
| Agent status | Detects 13 agent CLIs with no setup; also reads OSC 7501. | Authored OSC 7501; Activity view and unread badges. |
| Agent automation | `bctl`, MCP server, 15-skill plugin, tmux shim. | `rex` CLI, Lua scripting, Server API, agent skill. |
| Ports and files | Automatic SSH port forwarding; drag-and-drop upload. | Not documented in the sources checked. |

## Upgrades: live handover versus relaunch and resume

In both apps, closing the window leaves server-managed shells and coding agents running. The difference is what happens when the server itself upgrades or restarts.

**Rex's** [Linux upgrade docs](https://www.superlogical.com/rex/docs/linux/upgrading.md) say:

- On a **shared server**, upgrading ends every running program, and its sessions are restored.
- **Account and personal servers** keep running the old version and switch to the new one when their sessions end or the server stops. Your programs are not interrupted, but you stay on the old version until then.
- On Linux, the install script and package managers restart the running server automatically.

The docs describe no way to switch a running program to the new version.

When a Rex server restarts, for an update or a reboot, its sessions, tabs, and panes come back, and each program is **relaunched**. It resumes through the Program Resume Protocol or a resume rule, or it comes back as a shell in its last folder. Claude Code (with the `rex skill setup` hook) and Pi 1.6.1 or later resume their conversations. Codex, OpenCode, Gemini CLI, Copilot CLI, and Crush do not resume yet. Rex has saved sessions this way since Server 1.0.0. In the Windows preview, Undo Close keeps a closed pane or tab running for up to 5 minutes.

**BeagleTerm** hands your terminals to the new session server with their processes still running, on Linux WSL and SSH hosts. Agent chats and PowerShell consoles restart. On Windows, an app update still restarts the local session server and ends local processes. herdr shipped a live upgrade first; see [BeagleTerm vs herdr](../herdr/).

After any BeagleTerm restart, history, layouts, and transcripts stay on disk, and `/claude` and `/acp` chats reopen read-only, with **Resume** where the provider supports it. See [what BeagleTerm keeps across closes, upgrades, and restarts](../../guide/features/persistence/).

## Remote hosts, WSL, and phone access

- **Deploying to hosts.** BeagleTerm needs nothing installed in advance on a Linux x64 WSL distro or SSH host. On first connect, `/wsl` or `/workspace user@host` uploads the session server. SSH workspaces add automatic port forwarding and drag-and-drop upload (up to 50 MiB per `/upload`). Rex installs Rex Server on each machine with `rex server install`, a package repository, Nix, FreeBSD `pkg`, or a Windows Service, and covers more operating systems. Remote install onto a Windows PC over `ssh://` is not supported.
- **WSL.** BeagleTerm runs a session server inside the distro. Rex opens WSL as tabs from its Windows server; a Rex server inside WSL is not documented in the sources checked.
- **Phone access.** Rex's native iPhone and iPad app joins your tailnet without the Tailscale app, supports SSH jump hosts and proxies, and opens the same sessions as your desktop. BeagleTerm has no native mobile app. Its optional web host (`beagle-web`) serves your Inbox and terminals to a phone browser over your Tailscale tailnet, paired by QR code, with permissions set per device.

<!-- SCREENSHOT: beagleterm-wsl-ssh-ports.png | BeagleTerm on Windows 11 showing a WSL tab, an SSH workspace tab with automatic port forwarding open in the Ports drawer, and the session dock -->

See [how BeagleTerm deploys to WSL and SSH hosts](../../guide/features/remoting/) and [how phone access works](../../guide/features/phone-access/).

## Rendering, platforms, and coding agents

- **Rendering.** Rex is a native app on `libghostty` with GPU rendering: Metal on Mac, with a software fallback on Windows. BeagleTerm renders in a system WebView (Photino.NET, Svelte 5, and `xterm.js`). It gives up native GPU rendering for embedded widgets: PowerShell object grids, git panels, and live screen miniatures in the dock.
- **Desktop availability.** On Windows 11 x64 or Linux x64, BeagleTerm has public builds, while Rex's Windows client is an alpha and its Linux client is not out yet. On a Mac it is the reverse.
- **Coding agents.** Both read the OSC 7501 Program Status Protocol, which Hashimoto published. Rex's [agent skill](https://www.superlogical.com/rex/docs/automate/agent-skill.md) (`rex skill setup`) installs a skill and a hook for Claude Code and Codex, and the skill alone for OpenCode and Pi. BeagleTerm follows 13 agent CLIs with no setup, by process name, and collects their questions and the approval prompts of Claude Code, Codex CLI, and Gemini CLI in one Inbox.

See [how BeagleTerm runs and tracks coding agents](../../guide/features/coding-agents/).

## Sources

Checked on 2026-12-12:

- [Rex](https://www.superlogical.com/rex), [Rex docs](https://www.superlogical.com/rex/docs) and [Rex changelog](https://www.superlogical.com/rex/changelog)
- Rex docs: [session restore](https://www.superlogical.com/rex/docs/features/session-restore.md), [upgrading on Linux](https://www.superlogical.com/rex/docs/linux/upgrading.md), [installation](https://www.superlogical.com/rex/docs/installation.md), [running on Windows](https://www.superlogical.com/rex/docs/windows/running.md), [privacy](https://www.superlogical.com/rex/docs/security/privacy.md), [Adopt Rex at Work](https://www.superlogical.com/rex/docs/security/adopt-rex-at-work.md) and [agent skill](https://www.superlogical.com/rex/docs/automate/agent-skill.md)
- Mitchell Hashimoto, [Superlogical](https://mitchellh.com/writing/superlogical) (2026-07-29), and the OSC 7501 Program Status (2026-10-06) and libghostty 1.0 (2026-11-06) posts on [mitchellh.com/writing](https://mitchellh.com/writing)

## Related pages

- [How BeagleTerm compares](../): overview of all comparisons.
- [BeagleTerm vs herdr](../herdr/): comparing BeagleTerm with an Apache-2.0 agent terminal runtime.
- [BeagleTerm vs tmux and Zellij](../tmux-zellij/): host-installed multiplexers and BeagleTerm's built-in tmux shim.
- [BeagleTerm vs other terminals](../terminals/): Windows Terminal, WezTerm, Ghostty, kitty, Alacritty, Warp, Wave Terminal, Tabby, and iTerm2.
- [What BeagleTerm keeps](../../guide/features/persistence/): what survives closing the window, upgrading, or restarting the session server.
- [BeagleTerm's current limits](../../guide/reference/limitations/): the full list.
- [Install BeagleTerm](../../guide/install/): Windows installer, portable zip, and Linux archive.
