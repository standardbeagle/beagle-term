---
title: Install BeagleTerm
sidebar:
  label: Install
description: "Install BeagleTerm with one line on Windows 11, Linux x64, or macOS, or by hand from a release. BeagleTerm installs per user, and you can add bctl on its own."
head:
  - tag: title
    content: Install BeagleTerm on Windows, Linux or macOS - setup steps
---

BeagleTerm is a desktop terminal whose work keeps running when you close the window. It installs per user with [one line](#install-with-one-line) on Windows 11, Linux x64, or the macOS preview, and puts `bctl` (its command-line tool for driving sessions) on your `PATH`. You can also [install from a release by hand](#install-from-a-release-by-hand) or [add `bctl` on its own](#bctl-on-its-own) on a machine without the desktop app.

## Install with one line

**Windows 11 x64**, in PowerShell (Windows PowerShell 5.1 or PowerShell 7):

The one-line installer includes the .NET 10 and ASP.NET Core 10 runtimes in the Windows package. It does not download .NET separately or ask for administrator approval.

```powershell
irm https://raw.githubusercontent.com/standardbeagle/beagle-term/main/scripts/install.ps1 | iex
```

**Linux x64 and macOS** (Apple silicon or Intel), in a terminal:

```bash
curl -fsSL https://raw.githubusercontent.com/standardbeagle/beagle-term/main/scripts/install.sh | sh
```

Both installers pick the newest release (betas included), verify it against `SHA256SUMS`, install BeagleTerm's own files per user without admin rights, and add `bctl` to your `PATH`. After the install, `bctl` and `beagleterm` are found in shells opened from then on. When setup finishes, the installer starts BeagleTerm. On Linux, if WebKitGTK 4.1 is missing or neither `DISPLAY` nor `WAYLAND_DISPLAY` is set, `install.sh` skips launching and prints what to do next.

On **Linux**, the window needs WebKitGTK 4.1 and `libnotify`. `install.sh` never runs `sudo` itself, so if WebKitGTK 4.1 is missing it tells you which packages to add. Run the suggested command under [Linux](#linux), then start `beagleterm` from your desktop session.

On **macOS**, `install.sh` creates `~/Applications/BeagleTerm.app` and clears the quarantine flag on what it installs. See [macOS (preview)](#macos-preview) before installing.

## Verify the install

Start BeagleTerm and run `Get-Location` in the first tab, whose default prompt accepts bash and PowerShell commands; it should print a folder. A folder path confirms the window is connected to the local **session server**, the background process that owns your terminals and coding-agent chats so they keep running when the window closes.

<!-- SCREENSHOT: first-window-verify.png | BeagleTerm desktop window after first launch with Get-Location returning the current working directory path in the first tab, 1280x800, fresh local session -->

- If BeagleTerm opens but a session fails to connect, type `/report` in the window or run `bctl report` from another shell to open the [problem report](../reference/problem-report/) form there. The form lets you save a redacted report, and `bctl report` prints `no running BeagleTerm found` if no window is open.
- If BeagleTerm doesn't launch at all, check the [requirements](#requirements) for your platform and see [Troubleshooting](../troubleshooting/).

Once that works, continue with [Quick start](../first-session/).

## Installation details

| | Windows (`install.ps1`) | Linux and macOS (`install.sh`) |
| --- | --- | --- |
| App | `%LOCALAPPDATA%\BeagleTerm`, running the release's `Setup.exe` silently | `~/.local/opt/BeagleTerm` |
| Launch | Start Menu, Desktop shortcut, or `BeagleTerm` | App menu on Linux (`.desktop`), `~/Applications/BeagleTerm.app` on macOS, or `beagleterm` |
| `bctl` | `%LOCALAPPDATA%\BeagleTerm\current` is added to your user `PATH` | `~/.local/bin/bctl`; `~/.local/bin` is added to `PATH` in your shell's startup file if it isn't there |
| Updates | You choose when to download an update from BeagleTerm's signed update feed; a downloaded update waits until you click **Restart to update** | Run the line again; the app tells you when a newer release exists |

On Windows, a downloaded update waits until you click **Restart to update**. Programs in local terminals normally keep running, starting with v1.2.0-beta.4. If the session server runs from the install folder, the update ends those programs, so BeagleTerm asks before proceeding. If you update from an older release with its in-app button, let your local programs finish first. That update stops the local session server and ends those programs. See [Auto-update](../reference/auto-update/) for the full rules.

### Installer options

Pass options to `install.sh` after `sh -s --`, for example `curl -fsSL https://raw.githubusercontent.com/standardbeagle/beagle-term/main/scripts/install.sh | sh -s -- --version v1.2.0-beta.4`:

| Option | Effect |
| --- | --- |
| `--version <tag>` | Install this release instead of the newest. |
| `--prefix <dir>` | Install into `<dir>/BeagleTerm` instead of `~/.local/opt/BeagleTerm`. |
| `--bin-dir <dir>` | Put the launchers here instead of `~/.local/bin`. |
| `--no-modify-path` | Never edit a shell startup file. |
| `--no-launch` | Don't start BeagleTerm at the end. |
| `--dry-run` | Print what would be done and change nothing. |
| `--uninstall` | Remove the app, its launchers, and its menu entry. Your saved tab layouts (desktops), command history, and settings stay in `~/.config/beagleterm`. |

`--uninstall` leaves three things behind: the `PATH` line in your shell's startup file, `~/.dotnet` if an older framework-dependent release installed .NET 10 there with `dotnet-install.sh`, and any running session server. Save your work before stopping a leftover server, because `pkill -f '[B]eagleTerm.SessionServer'` ends the running programs of every BeagleTerm session server you own on that machine, including other instances. The brackets keep `pkill` from matching itself.

Because `irm | iex` can't pass parameters to a script, `install.ps1` reads the same settings from environment variables, or from matching parameters if you save the script first:

| Environment variable | Saved-script parameter | Effect |
| --- | --- | --- |
| `$env:BEAGLETERM_VERSION = 'v1.2.0-beta.4'` | `-Version` | Install this release instead of the newest. |
| `$env:BEAGLETERM_NO_LAUNCH = '1'` | `-NoLaunch` | Don't start BeagleTerm at the end. |
| `$env:BEAGLETERM_NO_PATH = '1'` | `-NoPath` | Don't add BeagleTerm to your user `PATH`. |
| `$env:BEAGLETERM_DRY_RUN = '1'` | `-DryRun` | Print what would be done and change nothing. |

If you installed with Setup (including the one-line installer), uninstall BeagleTerm from **Settings > Apps > Installed apps > BeagleTerm > Uninstall**.

The current release also ships `install.sh` and `install.ps1` as assets covered by `SHA256SUMS`, if you'd rather pin a release script than run the copy on `main`.

## Requirements

| Role | Supported | Notes |
| --- | --- | --- |
| Windows client | Windows 11 x64 | Per-user installer or portable zip; both self-update and include the .NET 10 runtime. Needs Microsoft's WebView2 Runtime for the window. |
| Linux client | Linux x64 | Needs WebKitGTK 4.1 (`libwebkit2gtk-4.1-0`) and `libnotify4`; see [Linux](#linux). Self-contained (no .NET needed). |
| macOS client (preview) | Apple silicon or Intel | Self-contained (no .NET needed). See [macOS (preview)](#macos-preview). |
| Remote hosts | Linux x64 | For WSL or SSH hosts you open by typing `/wsl` or `/workspace` in BeagleTerm's command bar. ARM64 (`aarch64`) hosts are refused; plain `/ssh user@host` terminals still work there. No .NET needed: BeagleTerm uploads its session server, or a smaller framework-dependent payload if .NET 10 is already installed. Needs a recent glibc-based system (not musl) with `libstdc++`, `libgcc_s`, `libssl`, and basic shell tools; ICU, CA certificates, and tzdata are used if present. |

If your company manages your Windows computer with AppLocker or a PowerShell script policy, see [BeagleTerm on a computer managed by your company](../managed-computers/).

## Install from a release by hand

Releases are published to [standardbeagle/beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases/releases). The current release is the beta [v1.2.0-beta.4](https://github.com/standardbeagle/beagle-term-releases/releases/tag/v1.2.0-beta.4); there is no stable release yet.

:::note[Links name the beta for now]
GitHub's `releases/latest` skips prereleases, so the links on this page point at the current beta directly. The one-line installers look the newest release up themselves.
:::

### Windows

Each Windows release ships the same build in two forms:

| Asset | What it does |
| --- | --- |
| [`BeagleTerm-beta-win-Setup.exe`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.4/BeagleTerm-beta-win-Setup.exe) | Installs per user into `%LOCALAPPDATA%\BeagleTerm` without administrator approval and adds Start Menu and Desktop shortcuts. Includes the .NET 10 runtime. |
| [`BeagleTerm-beta-win-Portable.zip`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.4/BeagleTerm-beta-win-Portable.zip) | Unzip the archive into any writable folder, such as a tools directory or USB drive, then run `BeagleTerm.exe`. The zip includes the .NET 10 runtime. |

Both forms update from BeagleTerm's signed update feed; see [Auto-update](../reference/auto-update/). Beta releases (`vX.Y.Z-beta.N`) ship `BeagleTerm-beta-win-*` and follow the beta channel, and stable releases will ship `BeagleTerm-win-Setup.exe` and `BeagleTerm-win-Portable.zip`.

The installer has no Authenticode signature yet, so Windows SmartScreen can warn on first install. [Check the installer against the release's `SHA256SUMS`](../troubleshooting/#windows-smartscreen-warning) first, then select **More info** and **Run anyway**. The in-app update feed is signed separately and doesn't cover this first download.

<!-- SCREENSHOT: smartscreen-more-info.png | Windows SmartScreen prompt showing "More info" expanded and "Run anyway" visible for BeagleTerm-beta-win-Setup.exe, default dialog size -->

### Linux

1. Install WebKitGTK 4.1 and `libnotify`. `install.sh` suggests these commands:

   On Ubuntu 24.04 or Debian 13:

   ```bash
   sudo apt install libwebkit2gtk-4.1-0 libnotify4
   ```

   On Fedora:

   ```bash
   sudo dnf install webkit2gtk4.1 libnotify
   ```

2. Download, verify, and unpack the release archive:

   ```bash
   curl -fsSLO https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.4/BeagleTerm-linux-x64.tar.gz
   curl -fsSLO https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.4/SHA256SUMS
   sha256sum --ignore-missing -c SHA256SUMS &&
     mkdir -p ~/.local/opt &&
     tar xzf BeagleTerm-linux-x64.tar.gz -C ~/.local/opt &&
     ~/.local/opt/BeagleTerm/BeagleTerm
   ```

There's no self-update on Linux yet. To upgrade by hand, choose **Close all** in the **≡** menu first; closing the window leaves the session server running, and **Close all** stops it and ends local work. Then remove `~/.local/opt/BeagleTerm` and unpack the new archive in its place (unpacking over an existing folder leaves removed files behind). Your desktops, command history, and settings live outside the install folder and are kept.

### macOS (preview)

:::caution[Preview]
macOS builds are an unsigned preview, not signed with an Apple Developer ID or notarized. Report what you find.
:::

Choose `osx-arm64` for Apple silicon or `osx-x64` for Intel. Download the archive and `SHA256SUMS`, verify the checksum, and unpack it:

```bash
TAG=v1.2.0-beta.4
# On Intel, use BeagleTerm-osx-x64.tar.gz instead of BeagleTerm-osx-arm64.tar.gz
curl -fsSLO https://github.com/standardbeagle/beagle-term-releases/releases/download/$TAG/BeagleTerm-osx-arm64.tar.gz
curl -fsSLO https://github.com/standardbeagle/beagle-term-releases/releases/download/$TAG/SHA256SUMS
shasum -a 256 --ignore-missing -c SHA256SUMS &&
  mkdir -p ~/.local/opt &&
  tar xzf BeagleTerm-osx-arm64.tar.gz -C ~/.local/opt &&
  ~/.local/opt/BeagleTerm/BeagleTerm
```

If macOS quarantines the download (for example, from a browser) and Gatekeeper blocks the unsigned app, clear the quarantine flag once after unpacking:

```bash
xattr -dr com.apple.quarantine ~/.local/opt/BeagleTerm
```

Unpacked by hand, the app has no `.app` bundle (the one-line installer creates one in `~/Applications`), and there's no DMG or self-update on macOS yet. To upgrade by hand, follow the Linux steps above and clear quarantine again if needed.

## Package managers

BeagleTerm isn't available through winget, Scoop, or Homebrew yet; those packages will come with the first stable release at the earliest. Use the [one-line installers](#install-with-one-line) or [install from a release by hand](#install-from-a-release-by-hand) for now.

Planned commands (not available yet):

- **winget:** `winget install StandardBeagle.BeagleTerm`
- **Scoop:** `scoop bucket add standardbeagle https://github.com/standardbeagle/scoop-bucket`, then `scoop install beagleterm`
- **Homebrew:** `brew install standardbeagle/tap/beagleterm`

## bctl on its own

`bctl` already ships inside the desktop app and inside every WSL and SSH host payload, and BeagleTerm adds it to `PATH` in its own terminals. Install it standalone only when you want to drive sessions from a shell or machine without the desktop app.

On **Windows**, download `bctl-windows-amd64.exe` from the [current release](https://github.com/standardbeagle/beagle-term-releases/releases/tag/v1.2.0-beta.4), verify it against `SHA256SUMS`, and put it on your `PATH` as `bctl.exe`.

On **Linux or macOS**, run the standalone installer script:

```bash
curl -fsSL https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.4/install-bctl.sh | BCTL_VERSION=v1.2.0-beta.4 sh
```

The script downloads the binary for your OS and architecture, verifies it against `SHA256SUMS`, and installs it to `~/.local/bin` (set `BCTL_INSTALL_DIR` to choose another directory). Without `BCTL_VERSION`, it picks the newest release automatically, betas included. Standalone binaries are also published as `bctl-linux-amd64`, `bctl-linux-arm64`, `bctl-darwin-amd64`, and `bctl-darwin-arm64`.

To build `bctl` from the latest source on `main` instead of installing the released binary, use Go 1.22 or later:

```bash
go install github.com/standardbeagle/beagle-term/tools/bctl@latest
```

The first beta named the tool `beaglectl`, so `install-bctl.sh` turns an existing `beaglectl` it installed in the same folder into a link to `bctl`.

## Optional pieces

All three of these ship with BeagleTerm, and none of them is required to use the app.

- **Agent plugin:** Ships skills and an MCP server (`bctl mcp`) that let a coding agent read terminals, split panes, post notices, and ask questions. Inside a BeagleTerm terminal, Claude Code loads it automatically. To install it elsewhere, see [Coding agents](../features/coding-agents/#the-agent-plugin).
- **Web host (`beagle-web`):** Lets you answer agent questions from a phone over your Tailscale network. It ships beside the app binary on Windows, Linux, and macOS, and stays off until you start it. All three platforms include the ASP.NET Core runtime it needs. On Windows, the web host uses ASP.NET Core 10 (`Microsoft.AspNetCore.App`), which the desktop app itself doesn't need. See [Phone access](../features/phone-access/).
- **`bctl`:** The command-line tool for terminals, background operations, hooks, and the web host. See [bctl on its own](#bctl-on-its-own).

## Build from source

Building from source requires the .NET 10 SDK, Node with pnpm, PowerShell 7, Go for `bctl`, and `tman` (the project's task runner). On Windows, run `tman publish-win` and then `tman install-win`; the resulting install is separate from an installer-based install. For Linux and macOS, see the [developer docs](../../docs/) and [CONTRIBUTING.md](https://github.com/standardbeagle/beagle-term/blob/main/CONTRIBUTING.md) for the full build workflow.
