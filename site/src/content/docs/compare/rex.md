---
title: BeagleTerm vs Rex
description: "Compare Rex terminal vs BeagleTerm, an open-source alternative: libghostty rendering, Windows and Linux clients, live upgrades, WSL, iOS, and where Rex wins."
head:
  - tag: title
    content: "Rex terminal vs BeagleTerm: an open-source alternative"
---

Both Rex and BeagleTerm keep your shells and coding agents running after you close the window. In BeagleTerm, a background **session server** owns your work, so the window only attaches and detaches. BeagleTerm is Apache-2.0 open source with public Windows 11 x64 and Linux x64 builds today. Rex comes from Superlogical, founded by Ghostty creator Mitchell Hashimoto, and is built on `libghostty`.

:::note[Choose Rex instead if...]
- You want a native GPU-rendered terminal built on `libghostty`.
- You want a released native iPhone and iPad app (requires iOS 26 or later).
- Your daily desktop is a Mac running macOS 15 or later: BeagleTerm on macOS is an unsigned preview.
- You need servers on macOS, FreeBSD, or x64 and ARM64 Windows: BeagleTerm's remote hosts must be Linux x64.
- You want to try MDM (managed-device) policy on Linux, macOS, or Windows, which is in preview on Rex Server.
- You want `rex do` automation and Rex's Server API.
:::

On Windows 11 x64 or Linux x64, start with [Install BeagleTerm](../../guide/install/). For Rex, see [Rex's installation docs](https://www.superlogical.com/rex/docs/installation.md).

## Upgrades: live handover versus relaunch and resume

What survives a server upgrade or restart in BeagleTerm depends on the event:

- **Closing the window.** Everything keeps running.
- **Live upgrade.** When BeagleTerm connects to a host whose session server is older, it can hand the terminals to the new one while they run on Linux and Windows.
- **BeagleTerm's own in-app update on Windows.** In the current release, it stops the local session server, so local programs end. In the next beta, the server normally keeps running.
- **Planned server stop.** In both releases, shells reopen in their folders and chats that can resume open again. In the current release, builds, tests, and dev servers start again from the beginning. In the next beta, builds, tests, and dev servers (not shells or chats) stay ended and offer **Run again**.
- **Reboot.** Only chats that can resume open again, and nothing is sent to them.

See [what BeagleTerm keeps across closes, upgrades, and restarts](../../guide/features/persistence/) for everything else.

Rex's [Linux upgrade docs](https://www.superlogical.com/rex/docs/linux/upgrading.md) list three server modes:

- A **shared server** ends every running program on upgrade, then restores its sessions.
- A **login server** restarts on the new version right away while sessions keep running.
- **Account and personal servers** stay on the old version until their sessions end or the server stops, so running programs aren't interrupted.

Beyond those modes, Rex's docs describe no live handover that moves a running process onto a newer server.

When a Mac or Linux Rex server restarts for an update or reboot, it restores sessions, tabs, and panes and relaunches each program. Per Rex's [session restore docs](https://www.superlogical.com/rex/docs/features/session-restore.md):

- Programs resume through Rex's Program Resume Protocol (where a program reports how to restart itself) or a resume rule, or reopen as a shell in their last folder.
- Claude Code (with the `rex skill setup` hook) and Pi releases after `1.6.1` resume their conversations. Built-in rules for Codex, OpenCode, Gemini CLI, Copilot CLI, and Crush have nothing reporting to them yet, so those don't resume.
- For Windows servers, Rex's [Windows running docs](https://www.superlogical.com/rex/docs/windows/running.md) and Linux upgrade docs disagree on whether running programs return after a restart.

## Rex terminal vs BeagleTerm side by side

| Area | BeagleTerm (current release) | Rex |
| --- | --- | --- |
| License | It's Apache-2.0 open source, and vendored XTerm.NET is MIT. | It uses Superlogical's [EULA terms](https://www.superlogical.com/terms), with no public source repo found. |
| Price | It's free. | It's free; Superlogical says it [always will be](https://www.superlogical.com/updates/rex-available-to-everyone) and can be self-hosted. |
| Accounts and telemetry | No account is needed. See [background Claude checks](#background-calls-when-claude-is-installed). | Rex's [privacy docs](https://www.superlogical.com/rex/docs/security/privacy.md) state no account, telemetry, or own crash reporting. Apple's opt-in iOS and TestFlight reports still apply. |
| Windows client | The main client ships as an unsigned installer or portable zip, not on winget. | It's an unsigned beta for Rex Discord members (an alpha in the December 3 post). Public release is planned for early 2027. |
| Linux client | It ships as a self-contained Linux x64 archive that needs WebKitGTK 4.1 and `libnotify4`. | None is out yet. A native Linux client is a 2027 focus. |
| Mac client | It ships as an unsigned preview for Apple silicon and Intel. | It's released; see [Sources](#sources) for versions. |
| Phone | An optional `beagle-web` host serves a phone browser over your tailnet (private Tailscale network). | It has a released native iPhone and iPad app. |
| Renderer | It uses a system WebView with `xterm.js`. | It's a native app on `libghostty` with GPU rendering. |
| Closing the window | Everything keeps running. | Sessions keep running when you close the client, and Undo Close brings back a closed pane or tab. |
| Server upgrade | Live upgrade keeps terminals running on Linux and Windows. BeagleTerm's own in-app update on Windows stops the local server; see [Upgrades](#upgrades-live-handover-versus-relaunch-and-resume). | Behavior depends on server mode, and Rex's docs describe no live handover. See [Upgrades](#upgrades-live-handover-versus-relaunch-and-resume). |
| Server restart or reboot | Planned stops reopen shells and resumable chats, and restart builds. Reboots reopen only resumable chats, with nothing sent. | Mac and Linux servers relaunch programs and resume supported chats. Rex's docs disagree about Windows. |
| Remote hosts | BeagleTerm uploads its session server to Linux x64 WSL and SSH hosts on first connect. | Rex Server runs on Mac, Linux, FreeBSD, and x64 or ARM64 Windows, with built-in Tailscale. |
| WSL | BeagleTerm runs a persistent session server inside a Linux x64 distro. | The Windows server can open WSL tabs; [Rex docs](https://www.superlogical.com/rex/docs) don't mention WSL. |
| Agent status | It recognizes 13 agent CLIs by name and collects waiting agents in **Inbox (beta)**, a queue of prompts needing you. | It installs agent skills and hooks with `rex skill setup`. |
| Agent automation | It provides the `bctl` command-line tool, a Model Context Protocol (MCP) server, an agent plugin, and a tmux shim for `tmux` scripts. | It provides the `rex` CLI, `rex do`, a Server API, and an agent skill. |
| Ports and files | It detects SSH TCP ports, offers forwarding, and supports drag-and-drop upload. | `rex forward` handles TCP, reverse, Unix sockets, and `ssh-agent`. It adds drag-and-drop upload, plus a Mac file browser and downloads. |

### Background calls when `claude` is installed

By default, where `claude` is installed, BeagleTerm sends text from quiet agent terminals and from waiting `/claude` messages to Claude on your account, using some of its quota. See [Privacy](../../privacy/#background-claude-checks) for what each check sends and how to turn them off.

## Remote hosts, WSL, and phone access

### Deploying to hosts, ports, and files

You don't need to install BeagleTerm on a Linux x64 SSH host. Type `/workspace user@host` in the command bar (the input line at the bottom of a tab), and BeagleTerm uploads its session server on first connect. An ARM64 host is refused with `"its processor (aarch64) cannot run the session server"`. On SSH workspaces, BeagleTerm detects listening TCP ports other than port 22 and offers to forward them. Forwarded ports end with the window. A port you forwarded by hand or marked **Always** is forwarded again when BeagleTerm detects it again. Dropping files on an SSH workspace uploads them over that connection with no size limit.

For hosts that can't run the session server, `/ssh user@host` and `/docker` run an ordinary client in a terminal on your current host's session server. They survive closing the window, though they end if your local machine stops or reboots.

Rex installs Rex Server on Mac, Linux, FreeBSD, or x64 and ARM64 Windows, including `winget` in the [Windows installation docs](https://www.superlogical.com/rex/docs/windows/installation.md). From your machine, `rex server install ssh://user@host` sets up a Linux host running systemd, showing each command and asking before running it. Rex Server has Tailscale built in. Per the [command line docs](https://www.superlogical.com/rex/docs/reference/cli.md), `rex forward` handles forward and reverse (`-R`) TCP ports, Unix sockets, `open` of a terminal's listening port, and `ssh-agent` forwarding. Dropping files on a remote shell copies them into its folder, and Rex for Mac includes a file browser with drag-and-drop between machines and to the desktop.

### WSL

Type `/wsl` in BeagleTerm's command bar to open a Linux x64 WSL distro with a persistent session server inside it. Port detection doesn't apply to WSL. Rex's [changelog](https://www.superlogical.com/rex/changelog) mentions WSL tabs opened from its Windows server, though its [docs](https://www.superlogical.com/rex/docs) don't mention WSL or running Rex Server inside a distro.

### Phone access

Rex's native iPhone and iPad app joins your tailnet without installing the Tailscale app, supports SSH jump hosts and SOCKS5 or HTTP proxies, and opens your desktop sessions. Since `1.0.3`, it can also pair without Tailscale.

BeagleTerm has no native mobile app. Its optional `beagle-web` host listens on `127.0.0.1` and connects through `tailscale serve`, serving your terminals and **Inbox (beta)** to a phone browser over your tailnet. The project runs no relay or pairing server, and phone access hasn't been tested end to end for this page.

See [how BeagleTerm deploys to WSL and SSH hosts](../../guide/features/remoting/) and [how phone access works](../../guide/features/phone-access/).

## Rendering, platforms, and coding agents

- **Rendering.** Rex is a native `libghostty` app with GPU rendering, including Metal shaders on Mac. Its changelog also mentions a software renderer without specifying which platforms use it. BeagleTerm renders in a system WebView using Photino.NET, Svelte 5, and `xterm.js`, which hosts embedded widgets like PowerShell object grids and git panels.
- **Coding agents.** Both apps read OSC 7501, an escape sequence programs print to report whether they're working or need input. Rex's [agent skill](https://www.superlogical.com/rex/docs/automate/agent-skill.md), installed with `rex skill setup`, adds a skill and hook for Claude Code and Codex, and the skill alone for OpenCode and Pi. The Antigravity CLI hook (`--agent agy`) is in preview. BeagleTerm reads approval prompts from the screen for Claude Code, Codex CLI, and Gemini CLI, collecting them in **Inbox (beta)**. Other agents appear there as needing you when they report state over OSC 7501 or through BeagleTerm's tools.

See [how BeagleTerm runs and tracks coding agents](../../guide/features/coding-agents/).

## Sources

Checked on 2026-12-31 against these releases from the [Rex changelog](https://www.superlogical.com/rex/changelog) and BeagleTerm:

- BeagleTerm `v1.2.0-beta.3`, released 2026-12-25.
- Rex for Mac `1.0.2`, released 2026-12-24.
- Rex for iOS `1.0.4`, released 2026-12-22, with `1.0.5-preview.2530` in preview on 2026-12-29.
- Rex for Windows `0.1.1-preview.63`, released 2026-12-28.
- Rex Server `1.0.1`, released 2026-12-03, with `1.1.0-preview.4` in preview on 2026-12-23.

References:

- [Rex](https://www.superlogical.com/rex), [Rex docs](https://www.superlogical.com/rex/docs), and [Rex is now available to everyone](https://www.superlogical.com/updates/rex-available-to-everyone) on 2026-12-03.
- Rex docs: [session restore](https://www.superlogical.com/rex/docs/features/session-restore.md), [upgrading on Linux](https://www.superlogical.com/rex/docs/linux/upgrading.md), [installation](https://www.superlogical.com/rex/docs/installation.md), [Windows installation](https://www.superlogical.com/rex/docs/windows/installation.md), [running on Windows](https://www.superlogical.com/rex/docs/windows/running.md), [privacy](https://www.superlogical.com/rex/docs/security/privacy.md), [command line](https://www.superlogical.com/rex/docs/reference/cli.md), [Adopt Rex at Work](https://www.superlogical.com/rex/docs/security/adopt-rex-at-work.md), and [agent skill](https://www.superlogical.com/rex/docs/automate/agent-skill.md).
- Mitchell Hashimoto, [Superlogical](https://mitchellh.com/writing/superlogical) on 2026-07-29, plus the OSC 7501 Program Status post on 2026-10-06 and `libghostty` 1.0 post on 2026-11-06 at [mitchellh.com/writing](https://mitchellh.com/writing).

## Related pages

- [How BeagleTerm compares](../): overview of all comparisons.
- [BeagleTerm vs herdr](../herdr/): comparing BeagleTerm with an Apache-2.0 agent terminal runtime.
- [BeagleTerm vs tmux and Zellij](../tmux-zellij/): host-installed multiplexers and BeagleTerm's built-in tmux shim.
- [BeagleTerm vs other terminals](../terminals/): Windows Terminal, WezTerm, Ghostty, kitty, Alacritty, Warp, Wave Terminal, Tabby, and iTerm2.
- [What BeagleTerm keeps](../../guide/features/persistence/): what survives closing the window, upgrading, or restarting the session server.
- [BeagleTerm's current limits](../../guide/reference/limitations/): the full list.
- [Install BeagleTerm](../../guide/install/): Windows installer, portable zip, and Linux archive.
