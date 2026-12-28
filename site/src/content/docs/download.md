---
title: Download BeagleTerm
description: Download BeagleTerm for Windows 11 x64 or Linux x64, verify the SHA-256 checksums, and get past the SmartScreen warning the first time you run the installer.
head:
  - tag: title
    content: Download BeagleTerm for Windows 11 x64 and Linux x64
---

Download BeagleTerm for Windows 11 x64 or Linux x64 from [standardbeagle/beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases/releases). The current release is the beta [v1.2.0-beta.2](https://github.com/standardbeagle/beagle-term-releases/releases/tag/v1.2.0-beta.2); there is no stable release yet. macOS preview archives are also in this beta (unsigned, not notarized, and not yet tested on a Mac), and remote hosts must be Linux x64.

:::note[Links name the beta for now]
GitHub's `releases/latest` link skips prereleases, so while every release is a beta it returns 404. The download links on this page name `v1.2.0-beta.2` until the first stable release, when they move to `releases/latest/download/`.
:::

## Windows

Requires Windows 11 x64. Both packages contain the same build, including `bctl`, the optional `beagle-web` phone host, and the agent plugin. The installer is not Authenticode-signed yet, so SmartScreen warns the first time you run it; see [Why Windows SmartScreen warns](#why-windows-smartscreen-warns).

| Asset | What it does |
| --- | --- |
| [`BeagleTerm-beta-win-Setup.exe`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.2/BeagleTerm-beta-win-Setup.exe) | Installs per user into `%LOCALAPPDATA%\BeagleTerm` and adds a Start Menu entry. No admin rights required. |
| [`BeagleTerm-beta-win-Portable.zip`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.2/BeagleTerm-beta-win-Portable.zip) | The same app in a folder. Unzip to any writable location and run `BeagleTerm.exe`. Nothing is registered with Windows. |

Both update themselves from the signed release feed; see [Auto-update](../guide/reference/auto-update/). Windows asset names carry the channel: beta releases (`vX.Y.Z-beta.N`) ship `BeagleTerm-beta-win-*` and follow the beta channel; stable releases ship `BeagleTerm-win-Setup.exe` and `BeagleTerm-win-Portable.zip`.

<!-- NEEDS SOURCE: winget package listing date (winget manifests are produced only for stable tags in .github/workflows/release.yml; the package is not listed yet) -->

## Linux x64

Download [`BeagleTerm-linux-x64.tar.gz`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.2/BeagleTerm-linux-x64.tar.gz). The archive includes `bctl`, `beagle-web`, and the agent plugin.

### Prerequisites

Install WebKitGTK 4.1 and `libnotify`:

- **Ubuntu 24.04 or Debian 13:** `sudo apt install libwebkit2gtk-4.1-0 libnotify4`
- **Fedora:** `sudo dnf install webkit2gtk4.1 libnotify`

Nothing else is needed. The archive carries the .NET runtime, and the ASP.NET Core runtime for the optional phone host `beagle-web`.

### Unpack and run

If you have not downloaded the archive yet:

```bash
curl -fsSLO https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.2/BeagleTerm-linux-x64.tar.gz
```

[Verify the download](#verify-the-download), then unpack and start BeagleTerm:

```bash
mkdir -p ~/.local/opt && tar xzf BeagleTerm-linux-x64.tar.gz -C ~/.local/opt
~/.local/opt/BeagleTerm/BeagleTerm
```

There is no self-update on Linux yet. The app tells you when a newer release exists, and the [one-line installer](../guide/install/#install-with-one-line) does the upgrade for you. To upgrade by hand, quit BeagleTerm, remove `~/.local/opt/BeagleTerm`, and unpack the newer archive in its place; unpacking over the old directory leaves files the newer version no longer ships. Your desktops, history, and settings live outside that directory and are kept.

## macOS (preview)

:::caution[Preview]
macOS builds are unsigned, not notarized, and not yet tested on a Mac.
:::

The current beta includes macOS archives: [`BeagleTerm-osx-arm64.tar.gz`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.2/BeagleTerm-osx-arm64.tar.gz) (Apple silicon) and [`BeagleTerm-osx-x64.tar.gz`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.2/BeagleTerm-osx-x64.tar.gz) (Intel). Both are self-contained and need no .NET install.

The [one-line installer](../guide/install/#install-with-one-line) creates an `.app` in `~/Applications` and clears the quarantine flag. Unpacked by hand, BeagleTerm runs from a terminal with no `.app` bundle; there is no DMG and no self-update. For by-hand steps, see [macOS preview](../guide/install/#macos-preview).

## bctl on its own

`bctl` ships inside the app and on every WSL or SSH host BeagleTerm deploys to, and BeagleTerm puts it on the `PATH` of its own terminals. Install it on its own only on a machine without the app.

On Linux or macOS:

```bash
curl -fsSL https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.2/install-bctl.sh | BCTL_VERSION=v1.2.0-beta.2 sh
```

The tool ships as `bctl`. The script downloads the binary for your OS and architecture, checks it against `SHA256SUMS`, and installs it to `~/.local/bin`. Set `BCTL_INSTALL_DIR` to install elsewhere. Without `BCTL_VERSION`, it picks the newest release, beta included.

v1.2.0-beta.1 named the tool `beaglectl`; the script turns an existing `beaglectl` it installed in the same folder into a link to `bctl`.

Individual binaries for `v1.2.0-beta.2`:

| Platform | Binary |
| --- | --- |
| Linux x64 | [`bctl-linux-amd64`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.2/bctl-linux-amd64) |
| Linux ARM64 | [`bctl-linux-arm64`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.2/bctl-linux-arm64) |
| macOS Intel | [`bctl-darwin-amd64`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.2/bctl-darwin-amd64) |
| macOS Apple silicon | [`bctl-darwin-arm64`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.2/bctl-darwin-arm64) |
| Windows x64 | [`bctl-windows-amd64.exe`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.2/bctl-windows-amd64.exe) |

With Go 1.22 or later:

```bash
go install github.com/standardbeagle/beagle-term/tools/bctl@latest
```

`@latest` builds the newest commit on the default branch, not a release tag.

## Verify the download

Every release includes [`SHA256SUMS`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.2/SHA256SUMS) covering all archives, installers, and `bctl` binaries.

Place `SHA256SUMS` beside the file you downloaded. On Linux, run:

```bash
sha256sum --ignore-missing -c SHA256SUMS
```

On macOS, which ships `shasum` rather than `sha256sum`:

```bash
shasum -a 256 --ignore-missing -c SHA256SUMS
```

On Windows PowerShell, print the hash and compare it with the matching line in `SHA256SUMS`:

```powershell
Get-FileHash .\BeagleTerm-beta-win-Setup.exe -Algorithm SHA256
```

## Why Windows SmartScreen warns

The Windows installer is not signed with Authenticode yet, so Windows SmartScreen warns on first install. Before you continue, check that the file came from the [releases page](https://github.com/standardbeagle/beagle-term-releases/releases) and that its [SHA-256 hash matches](#verify-the-download). Then select **More info**, then **Run anyway**.

<!-- SCREENSHOT: smartscreen-more-info.png | Windows SmartScreen dialog with "More info" expanded showing "Run anyway" for BeagleTerm-beta-win-Setup.exe, 1280x720 clean Windows 11 VM -->

Updates are protected separately: the update feed carries an ECDSA P-256 / SHA-256 detached signature that the app checks against a public key pinned in it; see [Auto-update](../guide/reference/auto-update/). The portable zip is not Authenticode-signed either. If you would rather run only a binary you built, [build from source](../guide/install/#build-from-source).

## Next steps

1. Verify your install by running `Get-Location` in the first tab, then see the full [install steps](../guide/install/) for optional pieces and source builds.
2. Run [your first session](../guide/first-session/) to connect a WSL or SSH host, close the window, and see your work come back.
3. Read [Limitations](../guide/reference/limitations/) for what BeagleTerm does not do yet.
4. See every release on the [releases page](https://github.com/standardbeagle/beagle-term-releases/releases).
