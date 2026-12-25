---
id: installation
title: Installation
sidebar_position: 1
---

# Installation

BeagleTerm installs with one line on every platform, from a release, or builds from source. The user
guide's Install page (`site/src/content/docs/guide/install.md`) is the canonical one for users; this page
adds what a contributor needs.

```powershell
irm https://raw.githubusercontent.com/standardbeagle/beagle-term/main/scripts/install.ps1 | iex   # Windows
```

```bash
curl -fsSL https://raw.githubusercontent.com/standardbeagle/beagle-term/main/scripts/install.sh | sh   # Linux, macOS
```

`scripts/install.ps1` runs the Velopack `Setup.exe` silently and puts `bctl` on the user `PATH`;
`scripts/install.sh` unpacks the release archive (`BeagleTerm-<rid>.tar.gz`) into `~/.local/opt/BeagleTerm`
with launchers, a menu entry and a `PATH` line. Both pick the newest release (prereleases included),
verify `SHA256SUMS`, ask nothing and upgrade on a re-run. `scripts/tests/install.test.sh` tests
`install.sh` offline; the installer smoke workflow runs both on clean hosted machines. There are no
MSI, DMG or AppImage packages.

## Install from a release (Windows)

A tag-driven pipeline (`.github/workflows/release.yml`, `scripts/release-windows.ps1`) publishes
signed Velopack releases to
[standardbeagle/beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases/releases).
The current release is the beta
[v1.2.0-beta.2](https://github.com/standardbeagle/beagle-term-releases/releases/tag/v1.2.0-beta.2);
there is no stable release yet. A beta's Windows assets carry the channel in their names:
[`BeagleTerm-beta-win-Setup.exe`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.2/BeagleTerm-beta-win-Setup.exe)
and
[`BeagleTerm-beta-win-Portable.zip`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.2/BeagleTerm-beta-win-Portable.zip)
(a stable release's are `BeagleTerm-win-Setup.exe` and `BeagleTerm-win-Portable.zip`). GitHub's
`releases/latest/download/` link skips prereleases and answers 404 while every release is a beta,
so these links name the beta; they move to `releases/latest/download/` at the first stable release
(`scripts/check-install-links.sh --bump <tag>` rewrites every one). `Setup.exe` installs per user into
`%LOCALAPPDATA%\BeagleTerm` without admin rights and the app updates itself. See
[Auto-update](/auto-update). The installer is not Authenticode-signed, so SmartScreen warns on
first install. A release install and a `tman install-win` install are separate installations.

## Supported platforms

| Role | Supported | Notes |
| --- | --- | --- |
| Desktop app (client) | Windows 11 x64 | Velopack `Setup.exe` (v1.2.0-beta.2 is a beta) or `tman install-win`. |
| Desktop app (client) | Linux x64 | Release archive (`scripts/release-unix.sh`), self-contained (`BEAGLE_SELF_CONTAINED`, since v1.2.0-beta.2). No self-update: re-run `install.sh`. |
| Desktop app (client) | macOS arm64/x64, **preview** | Release archive, self-contained (since v1.2.0-beta.2), unsigned and not notarized, not yet tested on a Mac. No self-update: re-run `install.sh`. |
| Remote host (WSL or SSH) | Linux x64 | The session server payload is built for `linux-x64` only. An ARM64 host is detected but has no payload to deploy. |

## Prerequisites

To build:

- **.NET 10 SDK**
- **Go**
- **Node.js** and **pnpm** (the frontend uses `pnpm-lock.yaml`)
- **PowerShell** 7+
- `tman`, the task runner every build, test and install command goes through (configured in `.tman.kdl`)

To run the installed Windows app:

- The **.NET 10 runtime**. The app is published framework-dependent.
- **WebView2 runtime** (included with Windows 11)

A remote host needs no .NET installation. If it has a .NET 10.x runtime, BeagleTerm deploys the smaller framework-dependent payload. Otherwise it deploys a self-contained one. Only the runtime counts: a newer SDK or a .NET 11 runtime does not qualify.

### Linux (building from source)

- libgtk-3-dev
- libwebkit2gtk-4.1-dev (running needs `libwebkit2gtk-4.1-0` and `libnotify4`)

### macOS (building from source)

- Xcode Command Line Tools

## Install from source

```bash
git clone https://github.com/standardbeagle/beagle-term.git
cd beagle-term

# Frontend dependencies, frozen to the lockfile
pnpm --dir src/BeagleTerm.Frontend install --frozen-lockfile

# Run the desktop app in development
dotnet run --project src/BeagleTerm
```

## Install on Windows

```powershell
tman publish-win     # builds publish/win-x64: cleans the output, embeds the session servers, verifies
tman install-win     # installs to %USERPROFILE%\.local\opt\beagle-term and adds a Start Menu shortcut
```

`install-win` stages and verifies the new version before it replaces the old one, and keeps the
old one if the replacement fails. If a BeagleTerm session server is running from the installation
being replaced, the installer leaves it running, swaps the directory, and hands its terminals to
the new build. It stops the daemon only when you pass `-NoLiveUpgrade`, or when the daemon pins
the directory or cannot hand over; work running in those sessions ends, and saved layouts and
transcripts are kept. Servers running from other directories, such as a dev build, are left alone.

To audit a published package without installing it, run `tman verify-package`.

## Verify the installation

The app has no `--version` flag. To check an install, launch BeagleTerm from the Start Menu and
open a local PowerShell session. To check a package directory, run `tman verify-package`.

## Development setup

Start the backend and frontend as named dev servers:

```bash
tman run --name backend  --replace --alias backend    # http://localhost:5280
tman run --name frontend --replace --alias frontend   # http://127.0.0.1:5273
```

### Running tests

```bash
tman gate      # per-change gate: ~4000 tests; ~55-65 s test phase plus the build
tman vitest    # frontend unit tests
tman check     # type check: the app and the browser tests
tman e2e       # full browser E2E suite (needs the dev servers and Docker fixtures)
```

Run tests through `tman`, not raw `dotnet test`. It clears orphaned processes that hold build
output. See `AGENTS.md` for the full command list.

For reproducible backend restores, packages come only from NuGet.org and the checked-in lock
files are authoritative. Run `dotnet restore --locked-mode`.

If a running application has locked the normal `bin` or `obj` output, provide an absolute,
disposable directory outside the checkout. `IsolatedBuildRoot` only isolates build intermediates
and outputs; it continues to use the normal NuGet package cache. Relative paths and paths that
resolve to the checkout or one of its descendants are rejected on every platform.

```powershell
$isolationRoot = Join-Path ([System.IO.Path]::GetTempPath()) "beagle-term-build"
dotnet restore tests/BeagleTerm.Tests --locked-mode -p:IsolatedBuildRoot=$isolationRoot
dotnet test tests/BeagleTerm.Tests -p:IsolatedBuildRoot=$isolationRoot --no-restore
Remove-Item -Recurse -LiteralPath $isolationRoot
```

The lock files cover the default restore. Publishing for a runtime identifier may introduce
RID-specific dependencies; validate and commit any intentional lock-file update before using
`--locked-mode` for that RID.

## Next steps

- [Configuration](/getting-started/configuration): Configure BeagleTerm
- [Quick Start](/getting-started/quick-start): Learn the basics
