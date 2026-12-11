---
title: Install
description: Get BeagleTerm running on Windows 11, from a release or from source, and add the optional pieces.
---

After this page you have BeagleTerm running, know how to keep it updated, and know which optional pieces exist.

## Requirements

- Windows 11 x64. Other client platforms build from source but are untested.
- For remote hosts: Linux x64 reachable over `wsl://` or SSH. The host needs nothing installed, or a .NET 10 runtime if you want the smaller framework-dependent payload.

## Install from a release

Releases are published to [standardbeagle/beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases). Each release carries two ways to install the same build:

| Asset | What it does |
| --- | --- |
| `BeagleTerm-win-Setup.exe` | Installs per user into `%LOCALAPPDATA%\BeagleTerm` and adds a Start Menu entry. No admin rights. |
| `BeagleTerm-win-Portable.zip` | The same app in a folder. Unzip it anywhere you can write, such as a USB drive or a tools folder, and run `BeagleTerm.exe`. Nothing is registered with Windows. |

Both update themselves from the signed release feed; see [Auto-update](../reference/auto-update/). A beta release (`vX.Y.Z-beta.N`) carries `BeagleTerm-beta-win-Setup.exe` and `BeagleTerm-beta-win-Portable.zip` instead, and an install from those follows the beta channel.

The installer is not signed with Authenticode, so Windows SmartScreen warns on first install. The update feed itself is signed.

## Optional pieces

Each of these comes with the app, and none is needed to use it.

- **Agent plugin.** Skills and an MCP server that let a coding agent drive BeagleTerm: terminals, panes, messages, notices. Inside a BeagleTerm terminal Claude Code loads it on its own. To use it elsewhere, see [Coding agents](../features/coding-agents/#the-agent-plugin).
- **Web host (`beagle-web`).** Answers your agents from a phone over your tailnet. It ships beside `BeagleTerm.exe` and runs only when you start it; see [Phone access](../features/phone-access/).
- **`beaglectl`.** The command-line tool. It ships beside the app and in every WSL/SSH host payload, and BeagleTerm puts it on the `PATH` of its own terminals. There is no separate download.

## Build from source

You need the .NET 10 SDK, Node with pnpm, PowerShell 7, Go (for `beaglectl`), and the `tman` task runner.

```powershell
tman publish-win     # produces publish/win-x64 (add -NoWeb to scripts/publish-windows.ps1 to leave out the web host)
tman install-win     # installs to %USERPROFILE%\.local\opt\beagle-term and adds a Start Menu entry
```

`tman install-win` and the Setup.exe install are separate installations. Pick one.

## Verify

Start BeagleTerm and type `Get-Location` in the first tab. A path in the output means the local session server started. Continue with [your first session](../first-session/).
