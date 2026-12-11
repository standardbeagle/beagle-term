---
title: Install
description: Get BeagleTerm running on Windows 11, from a release or from source.
---

After this page you have BeagleTerm running and know how to keep it updated.

## Requirements

- Windows 11 x64. Other client platforms build from source but are untested.
- For remote hosts: Linux x64 reachable over `wsl://` or SSH. The host needs nothing installed, or a .NET 10 runtime if you want the smaller framework-dependent payload.

## Install from a release

Releases are published to [standardbeagle/beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases). Download `BeagleTerm-win-Setup.exe` from the latest release and run it. It installs per user into `%LOCALAPPDATA%\BeagleTerm`.

The installer is not signed with Authenticode, so Windows SmartScreen warns on first install. The update feed itself is signed; see [Auto-update](/reference/auto-update/).

## Build from source

You need the .NET 10 SDK, Node with pnpm, PowerShell 7, and the `tman` task runner.

```powershell
tman publish-win     # produces publish/win-x64
tman install-win     # installs to %USERPROFILE%\.local\opt\beagle-term and adds a Start Menu entry
```

`tman install-win` and the Setup.exe install are separate installations. Pick one.

## Verify

Start BeagleTerm and type `Get-Location` in the first tab. A path in the output means the local session server started. Continue with [your first session](/first-session/).
