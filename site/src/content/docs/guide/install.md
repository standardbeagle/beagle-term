---
title: Install
description: Get BeagleTerm running on Windows 11 or Linux, or macOS as a preview, from a release or from source, and add the optional pieces.
---

After this page you have BeagleTerm running, know how to keep it updated, and know which optional pieces exist.

## Requirements

- Windows 11 x64 or Linux x64. macOS (Apple silicon or Intel) is a **preview**: unsigned, and not yet tested on a Mac. Windows has an installer that updates itself; Linux and macOS get an archive and the .NET 10 runtime as a prerequisite.
- For remote hosts: Linux x64 reachable over `wsl://` or SSH. The host needs nothing installed, or a .NET 10 runtime if you want the smaller framework-dependent payload.

## Install from a release

Releases are published to [standardbeagle/beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases/releases). The current release is the beta [v1.2.0-beta.1](https://github.com/standardbeagle/beagle-term-releases/releases/tag/v1.2.0-beta.1); there is no stable release yet.

:::note[Links name the beta for now]
GitHub's `releases/latest` link skips prereleases, so while every release is a beta it answers 404. The links on this page therefore name v1.2.0-beta.1. At the first stable release they move to `releases/latest/download/`.
:::

Each Windows release carries two ways to install the same build:

| Asset | What it does |
| --- | --- |
| [`BeagleTerm-beta-win-Setup.exe`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/BeagleTerm-beta-win-Setup.exe) | Installs per user into `%LOCALAPPDATA%\BeagleTerm` and adds a Start Menu entry. No admin rights. |
| [`BeagleTerm-beta-win-Portable.zip`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/BeagleTerm-beta-win-Portable.zip) | The same app in a folder. Unzip it anywhere you can write, such as a USB drive or a tools folder, and run `BeagleTerm.exe`. Nothing is registered with Windows. |

Both update themselves from the signed release feed; see [Auto-update](../reference/auto-update/). The Windows asset names carry the channel: a beta release (`vX.Y.Z-beta.N`) carries `BeagleTerm-beta-win-*`, and an install from those follows the beta channel; a stable release carries `BeagleTerm-win-Setup.exe` and `BeagleTerm-win-Portable.zip`. The Linux and macOS archive names carry no channel.

The installer is not signed with Authenticode, so Windows SmartScreen warns on first install. The update feed itself is signed.

## Optional pieces

Each of these comes with the app, and none is needed to use it.

- **Agent plugin.** Skills and an MCP server that let a coding agent drive BeagleTerm: terminals, panes, messages, notices. Inside a BeagleTerm terminal Claude Code loads it on its own. To use it elsewhere, see [Coding agents](../features/coding-agents/#the-agent-plugin).
- **Web host (`beagle-web`).** Answers your agents from a phone over your tailnet. It ships beside `BeagleTerm.exe` and runs only when you start it; see [Phone access](../features/phone-access/).
- **`beaglectl`.** The command-line tool. It ships beside the app and in every WSL/SSH host payload, and BeagleTerm puts it on the `PATH` of its own terminals. To use it on a machine without the app, see [beaglectl on its own](#beaglectl-on-its-own).

With winget, once the package is listed in the winget repository:

```powershell
winget install StandardBeagle.BeagleTerm
```

winget installs the same per-user `Setup.exe`. After that the app updates itself as above.

## Install on Linux

You need the .NET 10 runtime and WebKitGTK 4.1. On Ubuntu 24.04 or Debian 13:

```bash
sudo apt install libwebkit2gtk-4.1-0 libnotify4
```

On Fedora: `sudo dnf install webkit2gtk4.1 libnotify`.

Install the .NET 10 runtime from your distribution's packages if it has them (`dotnet-runtime-10.0`), or with Microsoft's script:

```bash
curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --runtime dotnet --channel 10.0
export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"   # add this line to your shell profile
```

`dotnet` must be on `PATH` for the shell that starts BeagleTerm: the app starts its session server with it.

Then download and unpack the app:

```bash
curl -fsSLO https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/BeagleTerm-linux-x64.tar.gz
mkdir -p ~/.local/opt && tar xzf BeagleTerm-linux-x64.tar.gz -C ~/.local/opt
~/.local/opt/BeagleTerm/BeagleTerm
```

The release's `SHA256SUMS` lists each archive's checksum: `sha256sum --ignore-missing -c SHA256SUMS`. There is no self-update on Linux yet. To upgrade, quit BeagleTerm, delete `~/.local/opt/BeagleTerm` and unpack the newer archive in its place; unpacking over the old directory would leave files the new version no longer ships. Your desktops, history and settings live elsewhere and are kept.

## Install on macOS (preview)

:::caution[Preview]
macOS builds are a preview. They are not signed with an Apple Developer ID or notarized, and they have not yet been tested on a Mac. Expect rough edges, and please report what you find.
:::

You need the .NET 10 runtime. Install it with Microsoft's installer from [dotnet.microsoft.com](https://dotnet.microsoft.com/download/dotnet/10.0) (".NET Runtime", Arm64 for Apple silicon, x64 for Intel), or with the script:

```bash
curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --runtime dotnet --channel 10.0
export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"   # add this line to your shell profile
```

Download the archive for your Mac (`osx-arm64` for Apple silicon, `osx-x64` for Intel) with `curl`, and unpack it. Use `curl` rather than a browser: macOS does not quarantine what `curl` downloads, so the unsigned app starts without a Gatekeeper prompt.

The current beta has no macOS archives. Set `TAG` to a release on the [releases page](https://github.com/standardbeagle/beagle-term-releases/releases) that lists `BeagleTerm-osx-arm64.tar.gz`, or [build from source](#build-from-source) until one does.

```bash
TAG=vX.Y.Z   # a release that has the macOS archives
curl -fsSLO https://github.com/standardbeagle/beagle-term-releases/releases/download/$TAG/BeagleTerm-osx-arm64.tar.gz
mkdir -p ~/.local/opt && tar xzf BeagleTerm-osx-arm64.tar.gz -C ~/.local/opt
~/.local/opt/BeagleTerm/BeagleTerm
```

If you downloaded the archive with a browser instead, macOS quarantines it and Gatekeeper refuses to start the unsigned app; on macOS 15 and later there is no Control-click way past it. Clear the quarantine once after unpacking:

```bash
xattr -dr com.apple.quarantine ~/.local/opt/BeagleTerm
```

The app runs from a terminal; there is no `.app` bundle or DMG yet, and no self-update. Upgrade as on Linux: quit BeagleTerm, delete `~/.local/opt/BeagleTerm`, unpack the newer archive, and clear its quarantine again if a browser downloaded it.

## beaglectl on its own

`beaglectl`, the command-line tool, ships inside the app and on every host BeagleTerm deploys to, so a BeagleTerm terminal already has it. To use it elsewhere, for example in a script on a machine you only reach over SSH, install it alone.

On Linux or macOS:

```bash
curl -fsSL https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/install-beaglectl.sh | BEAGLECTL_VERSION=v1.2.0-beta.1 sh
```

The script downloads the binary for your OS and architecture, checks it against the release's `SHA256SUMS`, and installs it to `~/.local/bin`. Set `BEAGLECTL_INSTALL_DIR` to install elsewhere. `BEAGLECTL_VERSION` picks the release. The script published with the first beta needs it, because without it that script asks for `releases/latest`; later scripts default to the newest release, a beta included.

Each release also carries the binaries themselves: `beaglectl-linux-amd64`, `beaglectl-linux-arm64`, `beaglectl-darwin-amd64`, `beaglectl-darwin-arm64` and `beaglectl-windows-amd64.exe`.

With Go 1.22 or later:

```bash
go install github.com/standardbeagle/beagle-term/tools/beaglectl@latest
```

## Build from source

You need the .NET 10 SDK, Node with pnpm, PowerShell 7, Go (for `beaglectl`), and the `tman` task runner.

```powershell
tman publish-win     # produces publish/win-x64 (add -NoWeb to scripts/publish-windows.ps1 to leave out the web host)
tman install-win     # installs to %USERPROFILE%\.local\opt\beagle-term and adds a Start Menu entry
```

`tman install-win` and the Setup.exe install are separate installations. Pick one.

## Verify

Start BeagleTerm and type `Get-Location` in the first tab. A path in the output means the local session server started. Continue with [your first session](../first-session/).
