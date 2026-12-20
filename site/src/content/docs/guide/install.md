---
title: Install BeagleTerm
sidebar:
  label: Install
description: "Install BeagleTerm with one line on Windows 11, Linux x64 or macOS, or by hand from a release. It needs no admin rights, and you can add bctl on its own."
head:
  - tag: title
    content: Install BeagleTerm on Windows, Linux or macOS - setup steps
---

Install BeagleTerm with [one line](#install-with-one-line) on Windows 11, Linux x64 or the macOS preview, or [by hand from a release](#install-from-a-release-by-hand). You can also [install `bctl` on its own](#bctl-on-its-own) to drive sessions from a machine without the app.

## Install with one line

No admin rights, nothing to install first, and running the same line again upgrades.

**Windows 11 x64**, in PowerShell (Windows PowerShell 5.1 or PowerShell 7):

```powershell
irm https://raw.githubusercontent.com/standardbeagle/beagle-term/main/scripts/install.ps1 | iex
```

**Linux x64 and macOS** (Apple silicon or Intel), in a terminal:

```bash
curl -fsSL https://raw.githubusercontent.com/standardbeagle/beagle-term/main/scripts/install.sh | sh
```

Both installers pick the newest release (a beta included), download it with the release's `SHA256SUMS`, refuse it if the checksum does not match, install it for your user, put `bctl` on your `PATH`, and start BeagleTerm. They ask nothing.

| | Windows (`install.ps1`) | Linux and macOS (`install.sh`) |
| --- | --- | --- |
| App | `%LOCALAPPDATA%\BeagleTerm`, through the Velopack `Setup.exe` (silent) | `~/.local/opt/BeagleTerm` |
| Launch | Start Menu, or `BeagleTerm` | App menu (`.desktop` entry; `~/Applications/BeagleTerm.app` on macOS), or `beagleterm` |
| `bctl` | `%LOCALAPPDATA%\BeagleTerm\current` is added to your user `PATH` | `~/.local/bin/bctl`; `~/.local/bin` is added to `PATH` in your shell's startup file if it is not there |
| Updates | The app updates itself from the signed feed | Run the line again; the app tells you when a newer release exists |

On **Linux** the window needs WebKitGTK 4.1. Most desktops have it; the installer tells you when it is missing, and it is one command to add (`sudo apt install libwebkit2gtk-4.1-0 libnotify4` on Ubuntu and Debian, `sudo dnf install webkit2gtk4.1 libnotify` on Fedora). The installer never runs `sudo` itself.

On **macOS** the build is a preview: not yet signed with an Apple Developer ID or notarized. `install.sh` clears the quarantine flag on what it installs, which is what lets an unsigned app start; there is nothing for you to do. The current beta, v1.2.0-beta.1, has no macOS archive, so on a Mac the line works from the first release that carries one.

From the next release the Linux and macOS archives are self-contained: they carry the .NET runtime and need nothing installed. The current beta's Linux archive is not, and for it `install.sh` installs the .NET 10 runtime into `~/.dotnet` with Microsoft's `dotnet-install.sh` (no `sudo`) and points the `beagleterm` launcher at it.

### Installer options

`install.sh` takes options after `sh -s --`, for example `curl -fsSL <url> | sh -s -- --version v1.2.0`:

| Option | Effect |
| --- | --- |
| `--version <tag>` | Install this release instead of the newest. |
| `--prefix <dir>` | Install into `<dir>/BeagleTerm` instead of `~/.local/opt/BeagleTerm`. |
| `--bin-dir <dir>` | Put the launchers here instead of `~/.local/bin`. |
| `--no-modify-path` | Never edit a shell startup file. |
| `--no-launch` | Do not start BeagleTerm at the end. |
| `--dry-run` | Print what would be done and change nothing. |
| `--uninstall` | Remove the app, its launchers and its menu entry. Your desktops, history and settings are kept. |

`install.ps1` reads the same settings from environment variables, because `irm | iex` cannot pass parameters: `$env:BEAGLETERM_VERSION = 'v1.2.0'`, `$env:BEAGLETERM_NO_LAUNCH = '1'`, `$env:BEAGLETERM_NO_PATH = '1'`, `$env:BEAGLETERM_DRY_RUN = '1'`. Saved to a file, it also takes `-Version`, `-NoLaunch`, `-NoPath` and `-DryRun`. To uninstall on Windows, use **Settings > Apps > Installed apps > BeagleTerm > Uninstall**.

Each release also carries both installers as assets (`install.sh`, `install.ps1`), covered by its `SHA256SUMS`, if you would rather pin one than run the copy on `main`.

## Requirements

| Role | Supported | Notes |
| --- | --- | --- |
| Windows client | Windows 11 x64 | Per-user installer or portable zip; both self-update. WebView2 is included with Windows 11. |
| Linux client | Linux x64 | Needs WebKitGTK 4.1 (`libwebkit2gtk-4.1-0`) and `libnotify4`. The current beta's archive also needs the .NET 10 runtime, which the one-line installer adds for you. No self-update yet; run the installer again to upgrade. |
| macOS client (preview) | Apple silicon or Intel | Unsigned, not notarized, and not yet tested on a Mac. No archive in the current beta. |
| Remote hosts (`/wsl` or `/workspace`) | Linux x64 | Nothing required on the host. If a .NET 10 runtime is installed, BeagleTerm uploads the smaller framework-dependent payload. |

## Install from a release by hand

Releases are published to [standardbeagle/beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases/releases). The current release is the beta [v1.2.0-beta.1](https://github.com/standardbeagle/beagle-term-releases/releases/tag/v1.2.0-beta.1); there is no stable release yet.

:::note[Links name the beta for now]
GitHub's `releases/latest` skips prereleases, so the links on this page point at the current beta directly. The one-line installers look the newest release up themselves.
:::

### Windows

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

### Linux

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

### macOS (preview)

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

Unpacked by hand, the app has no `.app` bundle (the one-line installer makes one in `~/Applications`), and there is no DMG or self-update on macOS yet. To upgrade by hand, do as on Linux: quit BeagleTerm, delete `~/.local/opt/BeagleTerm`, unpack the newer archive, and clear quarantine again if a browser downloaded it.

## Package managers

`winget install StandardBeagle.BeagleTerm`, `scoop install beagleterm` (from the `standardbeagle` bucket) and `brew install standardbeagle/tap/beagleterm` work once the first stable release is listed there. Until then, use the one-line installers.

## bctl on its own

`bctl` ships inside the desktop app and inside every WSL and SSH host payload, and BeagleTerm adds it to `PATH` in its own terminals. Install it standalone only when you want to drive sessions from a shell or machine without the app.

On Linux or macOS:

```bash
curl -fsSL https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/install-beaglectl.sh | BEAGLECTL_VERSION=v1.2.0-beta.1 sh
```

The script downloads the binary for your OS and architecture, verifies it against `SHA256SUMS`, and installs it to `~/.local/bin`. Set `BEAGLECTL_INSTALL_DIR` to choose another directory. The v1.2.0-beta.1 script requires `BEAGLECTL_VERSION`, because without it the script queries `releases/latest`, which returns 404 while every release is a beta. Later scripts pick the newest release automatically.

Releases up to v1.2.0-beta.1 name the tool `beaglectl`; later releases ship it as `bctl` (`install-bctl.sh`, `bctl-<os>-<arch>`), with a `beaglectl` link for scripts that still use the old name. Each release also includes standalone binaries: `bctl-linux-amd64`, `bctl-linux-arm64`, `bctl-darwin-amd64`, `bctl-darwin-arm64`, and `bctl-windows-amd64.exe`.

With Go 1.22 or later:

```bash
go install github.com/standardbeagle/beagle-term/tools/bctl@latest
```

## Optional pieces

All three ship with the app and none is required to use it:

- **Agent plugin.** Skills and an MCP server (`bctl mcp`) that let a coding agent read terminals, split panes, post notices, and ask questions. Inside a BeagleTerm terminal, Claude Code loads it automatically. To install it elsewhere, see [Coding agents](../features/coding-agents/#the-agent-plugin).
- **Web host (`beagle-web`).** Lets you answer agent questions from a phone over your tailnet. It ships beside the app binary on Windows and Linux and stays off until you start it. It needs the ASP.NET Core 10 runtime (`Microsoft.AspNetCore.App`), which the desktop app itself does not; on Linux, install it with Microsoft's install script and `--runtime aspnetcore --channel 10.0`. See [Phone access](../features/phone-access/).
- **`bctl`.** The command-line tool for terminals, background operations, hooks, and the web host. See [bctl on its own](#bctl-on-its-own).

## Verify the install

Start BeagleTerm and run `Get-Location` in the first tab.

<!-- SCREENSHOT: first-window-verify.png | BeagleTerm desktop window after first launch with Get-Location returning the current working directory path in the first tab, 1280x800, fresh local session -->

A directory path in the output confirms the local session server started. If something fails to connect or launch, type `/report` or run `bctl report` to save a redacted [problem report](../reference/problem-report/).

Continue with [Quick start](../first-session/).

## Build from source

Building from source requires the .NET 10 SDK, Node with pnpm, PowerShell 7, Go (for `bctl`), and `tman`. On Windows, run `tman publish-win` and then `tman install-win`; the result is separate from an installer-based install. For Linux and macOS, see the [developer docs](../../docs/) and [CONTRIBUTING.md](https://github.com/standardbeagle/beagle-term/blob/main/CONTRIBUTING.md) for the full build workflow.
