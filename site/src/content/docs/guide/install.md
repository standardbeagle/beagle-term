---
title: Install BeagleTerm
sidebar:
  label: Install
description: Install BeagleTerm on Windows 11 with the self-updating installer or portable zip, or unpack the Linux x64 archive. Add beaglectl, then verify a first session.
head:
  - tag: title
    content: Install BeagleTerm on Windows 11 or Linux x64 - setup steps
---

Install BeagleTerm on [Windows 11](#windows) with the self-updating installer or portable zip, or unpack the [Linux x64](#linux) release archive. The [macOS preview](#macos-preview) is unsigned and untested, with no archive in the current beta. You can also [install `beaglectl` on its own](#beaglectl-on-its-own) to drive sessions from a machine without the app.

## Requirements

| Role | Supported | Notes |
| --- | --- | --- |
| Windows client | Windows 11 x64 | Per-user installer or portable zip; both self-update. WebView2 is included with Windows 11. |
| Linux client | Linux x64 | Release archive. Requires the .NET 10 runtime, WebKitGTK 4.1 (`libwebkit2gtk-4.1-0`) and `libnotify4`. No self-update yet. |
| macOS client (preview) | Apple silicon or Intel | Unsigned, not notarized, and not yet tested on a Mac. Requires the .NET 10 runtime. No archive in the current beta. |
| Remote hosts (`/wsl` or `/workspace`) | Linux x64 | Nothing required on the host. If a .NET 10 runtime is installed, BeagleTerm uploads the smaller framework-dependent payload. |

## Windows

Releases are published to [standardbeagle/beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases/releases). The current release is the beta [v1.2.0-beta.1](https://github.com/standardbeagle/beagle-term-releases/releases/tag/v1.2.0-beta.1); there is no stable release yet.

:::note[Links name the beta for now]
GitHub's `releases/latest` skips prereleases, so the links on this page point at the current beta directly.
:::

Each Windows release ships the same build in two forms:

| Asset | What it does |
| --- | --- |
| [`BeagleTerm-beta-win-Setup.exe`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/BeagleTerm-beta-win-Setup.exe) | Installs per user into `%LOCALAPPDATA%\BeagleTerm` and adds a Start Menu entry. No admin rights required. |
| [`BeagleTerm-beta-win-Portable.zip`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/BeagleTerm-beta-win-Portable.zip) | Unpacks into any writable folder, such as a tools directory or USB drive. Run `BeagleTerm.exe`. Nothing is registered with Windows. |

Both update themselves from the signed release feed; see [Auto-update](../reference/auto-update/). Beta releases (`vX.Y.Z-beta.N`) ship `BeagleTerm-beta-win-*` and follow the beta channel; stable releases ship `BeagleTerm-win-Setup.exe` and `BeagleTerm-win-Portable.zip`.

The installer has no Authenticode signature yet, so Windows SmartScreen warns on first install. [Check the installer against the release's `SHA256SUMS`](../troubleshooting/#windows-smartscreen-warning) first, then select **More info** and **Run anyway**. The in-app update feed is signed separately, which does not cover this first download.

<!-- SCREENSHOT: smartscreen-more-info.png | Windows SmartScreen prompt showing "More info" expanded and "Run anyway" visible for BeagleTerm-beta-win-Setup.exe, default dialog size -->

**winget (not listed yet).** Winget manifests are built only for stable tags, so `StandardBeagle.BeagleTerm` is not in winget while every release is a beta. Once listed, `winget install StandardBeagle.BeagleTerm` will install the same per-user build as `BeagleTerm-win-Setup.exe`.

## Linux

1. Install WebKitGTK 4.1 and `libnotify`.

   On Ubuntu 24.04 or Debian 13:

   ```bash
   sudo apt install libwebkit2gtk-4.1-0 libnotify4
   ```

   On Fedora:

   ```bash
   sudo dnf install webkit2gtk4.1 libnotify
   ```

2. Install the .NET 10 runtime from your distribution packages (`dotnet-runtime-10.0`), or with Microsoft's install script:

   ```bash
   curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --runtime dotnet --channel 10.0
   export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"   # add to your shell profile
   ```

   `dotnet` must be on `PATH` for the shell that starts BeagleTerm, because the app launches its local session server with it.

3. Download, verify, and unpack the release archive:

   ```bash
   curl -fsSLO https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/BeagleTerm-linux-x64.tar.gz
   curl -fsSLO https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/SHA256SUMS
   sha256sum --ignore-missing -c SHA256SUMS &&
     mkdir -p ~/.local/opt &&
     tar xzf BeagleTerm-linux-x64.tar.gz -C ~/.local/opt &&
     ~/.local/opt/BeagleTerm/BeagleTerm
   ```

There is no self-update on Linux yet. To upgrade, quit BeagleTerm, remove `~/.local/opt/BeagleTerm`, and unpack the new archive in its place (unpacking over it leaves removed files behind). Desktops, history, and settings live outside the install folder and are kept.

## macOS (preview)

:::caution[Preview]
macOS builds are a preview. They are not signed with an Apple Developer ID or notarized, and they have not yet been tested on a Mac. Report what you find.

The current beta has no macOS archives. Set `TAG` in step 2 to a release on the [releases page](https://github.com/standardbeagle/beagle-term-releases/releases) that lists `BeagleTerm-osx-arm64.tar.gz`, or [build from source](#build-from-source) until one does.
:::

1. Install the .NET 10 runtime from [dotnet.microsoft.com](https://dotnet.microsoft.com/download/dotnet/10.0) (".NET Runtime", Arm64 for Apple silicon, x64 for Intel), or with Microsoft's script:

   ```bash
   curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --runtime dotnet --channel 10.0
   export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"   # add to your shell profile
   ```

2. Download the archive with `curl` (`osx-arm64` for Apple silicon, `osx-x64` for Intel). Using `curl` avoids browser quarantine so the unsigned binary starts without a Gatekeeper prompt.

   ```bash
   TAG=vX.Y.Z   # a release that includes macOS archives
   curl -fsSLO https://github.com/standardbeagle/beagle-term-releases/releases/download/$TAG/BeagleTerm-osx-arm64.tar.gz
   mkdir -p ~/.local/opt && tar xzf BeagleTerm-osx-arm64.tar.gz -C ~/.local/opt
   ~/.local/opt/BeagleTerm/BeagleTerm
   ```

If you downloaded the archive in a browser, macOS quarantines it and Gatekeeper refuses to run the unsigned app (on macOS 15 and later, Control-click no longer bypasses it). Clear the quarantine flag once after unpacking:

```bash
xattr -dr com.apple.quarantine ~/.local/opt/BeagleTerm
```

There is no `.app` bundle, DMG, or self-update on macOS yet. Upgrade the same way as on Linux: quit BeagleTerm, delete `~/.local/opt/BeagleTerm`, unpack the newer archive, and clear quarantine again if a browser downloaded it.

## beaglectl on its own

`beaglectl` ships inside the desktop app and inside every WSL and SSH host payload, and BeagleTerm adds it to `PATH` in its own terminals. Install it standalone only when you want to drive sessions from a shell or machine without the app.

On Linux or macOS:

```bash
curl -fsSL https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/install-beaglectl.sh | BEAGLECTL_VERSION=v1.2.0-beta.1 sh
```

The script downloads the binary for your OS and architecture, verifies it against `SHA256SUMS`, and installs it to `~/.local/bin`. Set `BEAGLECTL_INSTALL_DIR` to choose another directory. The v1.2.0-beta.1 script requires `BEAGLECTL_VERSION`, because without it the script queries `releases/latest`, which returns 404 while every release is a beta. Later scripts pick the newest release automatically.

Each release also includes standalone binaries: `beaglectl-linux-amd64`, `beaglectl-linux-arm64`, `beaglectl-darwin-amd64`, `beaglectl-darwin-arm64`, and `beaglectl-windows-amd64.exe`.

With Go 1.22 or later:

```bash
go install github.com/standardbeagle/beagle-term/tools/beaglectl@latest
```

## Optional pieces

All three ship with the app and none is required to use it:

- **Agent plugin.** Skills and an MCP server (`beaglectl mcp`) that let a coding agent read terminals, split panes, post notices, and ask questions. Inside a BeagleTerm terminal, Claude Code loads it automatically. To install it elsewhere, see [Coding agents](../features/coding-agents/#the-agent-plugin).
- **Web host (`beagle-web`).** Lets you answer agent questions from a phone over your tailnet. It ships beside the app binary on Windows and Linux and stays off until you start it. It needs the ASP.NET Core 10 runtime (`Microsoft.AspNetCore.App`), which the desktop app itself does not; on Linux, install it with Microsoft's install script and `--runtime aspnetcore --channel 10.0`. See [Phone access](../features/phone-access/).
- **`beaglectl`.** The command-line tool for terminals, background operations, hooks, and the web host. See [beaglectl on its own](#beaglectl-on-its-own).

## Verify the install

Start BeagleTerm and run `Get-Location` in the first tab.

<!-- SCREENSHOT: first-window-verify.png | BeagleTerm desktop window after first launch with Get-Location returning the current working directory path in the first tab, 1280x800, fresh local session -->

A directory path in the output confirms the local session server started. If something fails to connect or launch, type `/report` or run `beaglectl report` to save a redacted [problem report](../reference/problem-report/).

Continue with [Quick start](../first-session/).

## Build from source

Building from source requires the .NET 10 SDK, Node with pnpm, PowerShell 7, Go (for `beaglectl`), and `tman`. On Windows, run `tman publish-win` and then `tman install-win`; the result is separate from an installer-based install. For Linux and macOS, see the [developer docs](../../docs/) and [CONTRIBUTING.md](https://github.com/standardbeagle/beagle-term/blob/main/CONTRIBUTING.md) for the full build workflow.
