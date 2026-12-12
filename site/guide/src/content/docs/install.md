---
title: Install
description: Install BeagleTerm on Windows, Linux or macOS with one line, keep it updated, and add the optional pieces.
---

After this page you have BeagleTerm running, know how to keep it updated, and know which optional pieces exist.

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

Both installers pick the newest release (a beta included), download it with the release's `SHA256SUMS`, refuse it if the checksum does not match, install it for your user, put `beaglectl` on your `PATH`, and start BeagleTerm. They ask nothing.

| | Windows (`install.ps1`) | Linux and macOS (`install.sh`) |
| --- | --- | --- |
| App | `%LOCALAPPDATA%\BeagleTerm`, through the Velopack `Setup.exe` (silent) | `~/.local/opt/BeagleTerm` |
| Launch | Start Menu, or `BeagleTerm` | App menu (`.desktop` entry; `~/Applications/BeagleTerm.app` on macOS), or `beagleterm` |
| `beaglectl` | `%LOCALAPPDATA%\BeagleTerm\current` is added to your user `PATH` | `~/.local/bin/beaglectl`; `~/.local/bin` is added to `PATH` in your shell's startup file if it is not there |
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

## Install from a release by hand

Releases are published to [standardbeagle/beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases/releases). The current release is the beta [v1.2.0-beta.1](https://github.com/standardbeagle/beagle-term-releases/releases/tag/v1.2.0-beta.1); there is no stable release yet.

:::note[Links name the beta for now]
GitHub's `releases/latest` link skips prereleases, so while every release is a beta it answers 404. The links on this page therefore name v1.2.0-beta.1. At the first stable release they move to `releases/latest/download/`. The one-line installers do not depend on this: they look the newest release up themselves.
:::

Each Windows release carries two ways to install the same build:

| Asset | What it does |
| --- | --- |
| [`BeagleTerm-beta-win-Setup.exe`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/BeagleTerm-beta-win-Setup.exe) | Installs per user into `%LOCALAPPDATA%\BeagleTerm` and adds a Start Menu entry. No admin rights. |
| [`BeagleTerm-beta-win-Portable.zip`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/BeagleTerm-beta-win-Portable.zip) | The same app in a folder. Unzip it anywhere you can write, such as a USB drive or a tools folder, and run `BeagleTerm.exe`. Nothing is registered with Windows. |

Both update themselves from the signed release feed; see [Auto-update](../reference/auto-update/). The Windows asset names carry the channel: a beta release (`vX.Y.Z-beta.N`) carries `BeagleTerm-beta-win-*`, and an install from those follows the beta channel; a stable release carries `BeagleTerm-win-Setup.exe` and `BeagleTerm-win-Portable.zip`. The Linux and macOS archive names carry no channel.

The installer is not signed with Authenticode yet, so Windows SmartScreen warns when a browser downloaded it ("More info", then "Run anyway"). `install.ps1` downloads it without that prompt and checks its checksum instead. The update feed itself is signed.

On Linux and macOS, the archive is `BeagleTerm-linux-x64.tar.gz`, `BeagleTerm-osx-arm64.tar.gz` or `BeagleTerm-osx-x64.tar.gz`. Unpack it into `~/.local/opt` and run `~/.local/opt/BeagleTerm/BeagleTerm`:

```bash
curl -fsSLO https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/BeagleTerm-linux-x64.tar.gz
mkdir -p ~/.local/opt && tar xzf BeagleTerm-linux-x64.tar.gz -C ~/.local/opt
~/.local/opt/BeagleTerm/BeagleTerm
```

The release's `SHA256SUMS` lists each archive's checksum: `sha256sum --ignore-missing -c SHA256SUMS`. To upgrade by hand, quit BeagleTerm, delete `~/.local/opt/BeagleTerm` and unpack the newer archive in its place; unpacking over the old directory would leave files the new version no longer ships. Your desktops, history and settings live elsewhere and are kept. On a Mac, if a browser downloaded the archive, clear its quarantine once after unpacking: `xattr -dr com.apple.quarantine ~/.local/opt/BeagleTerm`.

## Package managers

`winget install StandardBeagle.BeagleTerm`, `scoop install beagleterm` (from the `standardbeagle` bucket) and `brew install standardbeagle/tap/beagleterm` work once the first stable release is listed there. Until then, use the one-line installers.

## Optional pieces

Each of these comes with the app, and none is needed to use it.

- **Agent plugin.** Skills and an MCP server that let a coding agent drive BeagleTerm: terminals, panes, messages, notices. Inside a BeagleTerm terminal Claude Code loads it on its own. For other agents, or an agent started outside BeagleTerm, run `beaglectl agents setup --agent claude` (or `codex`, `opencode`, `gemini`, `copilot`, `all`); see [Coding agents](../features/coding-agents/#the-agent-plugin).
- **Web host (`beagle-web`).** Answers your agents from a phone over your tailnet. It ships beside the app and runs only when you start it; see [Phone access](../features/phone-access/).
- **`beaglectl`.** The command-line tool. It ships beside the app and in every WSL/SSH host payload, and BeagleTerm puts it on the `PATH` of its own terminals; the one-line installers also put it on yours. To use it on a machine without the app, see [beaglectl on its own](#beaglectl-on-its-own).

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

## Remote hosts

A WSL distro or SSH host needs nothing installed: BeagleTerm deploys its session server there on the first connect. It must be Linux x64. With a .NET 10 runtime present the smaller framework-dependent payload is used; see [Remoting](../features/remoting/).

## Build from source

You need the .NET 10 SDK, Node with pnpm, PowerShell 7, Go (for `beaglectl`), and the `tman` task runner.

```powershell
tman publish-win     # produces publish/win-x64 (add -NoWeb to scripts/publish-windows.ps1 to leave out the web host)
tman install-win     # installs to %USERPROFILE%\.local\opt\beagle-term and adds a Start Menu entry
```

`tman install-win` and the Setup.exe install are separate installations. Pick one.

## Verify

Start BeagleTerm and type `Get-Location` in the first tab. A path in the output means the local session server started. Continue with [your first session](../first-session/).
