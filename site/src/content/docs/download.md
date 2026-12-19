---
title: Download BeagleTerm
description: Download BeagleTerm for Windows 11 x64 or Linux x64, verify the SHA-256 checksums, and get past the SmartScreen warning the first time you run the installer.
head:
  - tag: title
    content: Download BeagleTerm for Windows 11 x64 and Linux x64
---

Download BeagleTerm for Windows 11 x64 or Linux x64 from [standardbeagle/beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases/releases). The current release is the beta [v1.2.0-beta.1](https://github.com/standardbeagle/beagle-term-releases/releases/tag/v1.2.0-beta.1); there is no stable release yet. macOS builds are an untested preview with no archive in this beta, and remote hosts must be Linux x64.

:::note[Links name the beta for now]
GitHub's `releases/latest` link skips prereleases, so while every release is a beta it returns 404. The download links on this page name `v1.2.0-beta.1` until the first stable release, when they move to `releases/latest/download/`.
:::

## Windows

Requires Windows 11 x64. Both packages contain the same build, including `bctl`, the optional `beagle-web` phone host, and the agent plugin. The installer is not Authenticode-signed yet, so SmartScreen warns the first time you run it; see [Why Windows SmartScreen warns](#why-windows-smartscreen-warns).

| Asset | What it does |
| --- | --- |
| [`BeagleTerm-beta-win-Setup.exe`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/BeagleTerm-beta-win-Setup.exe) | Installs per user into `%LOCALAPPDATA%\BeagleTerm` and adds a Start Menu entry. No admin rights required. |
| [`BeagleTerm-beta-win-Portable.zip`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/BeagleTerm-beta-win-Portable.zip) | The same app in a folder. Unzip to any writable location and run `BeagleTerm.exe`. Nothing is registered with Windows. |

Both update themselves from the signed release feed; see [Auto-update](../guide/reference/auto-update/). Windows asset names carry the channel: beta releases (`vX.Y.Z-beta.N`) ship `BeagleTerm-beta-win-*` and follow the beta channel; stable releases ship `BeagleTerm-win-Setup.exe` and `BeagleTerm-win-Portable.zip`.

<!-- NEEDS SOURCE: winget package listing date (winget manifests are produced only for stable tags in .github/workflows/release.yml; the package is not listed yet) -->

## Linux x64

Download [`BeagleTerm-linux-x64.tar.gz`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/BeagleTerm-linux-x64.tar.gz). The archive includes `bctl`, `beagle-web`, and the agent plugin.

### Prerequisites

Install WebKitGTK 4.1 and `libnotify`:

- **Ubuntu 24.04 or Debian 13:** `sudo apt install libwebkit2gtk-4.1-0 libnotify4`
- **Fedora:** `sudo dnf install webkit2gtk4.1 libnotify`

Install the .NET 10 runtime from your distribution's packages (`dotnet-runtime-10.0`) or with Microsoft's install script:

```bash
curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --runtime dotnet --channel 10.0
export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"
```

Add the `export` line to your shell profile. `dotnet` must be on `PATH` for the shell that starts BeagleTerm, because the app starts its session server with it.

The optional phone host, `beagle-web`, also needs the ASP.NET Core runtime (`aspnetcore-runtime-10.0`, or `--runtime aspnetcore` with the install script). The app itself does not.

### Unpack and run

If you have not downloaded the archive yet:

```bash
curl -fsSLO https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/BeagleTerm-linux-x64.tar.gz
```

[Verify the download](#verify-the-download), then unpack and start BeagleTerm:

```bash
mkdir -p ~/.local/opt && tar xzf BeagleTerm-linux-x64.tar.gz -C ~/.local/opt
~/.local/opt/BeagleTerm/BeagleTerm
```

There is no self-update on Linux yet. To upgrade, quit BeagleTerm, remove `~/.local/opt/BeagleTerm`, and unpack the newer archive in its place; unpacking over the old directory leaves files the newer version no longer ships. Your desktops, history, and settings live outside that directory and are kept.

## macOS (preview)

:::caution[Preview: no archive in this beta]
macOS builds are an unsigned, unnotarized preview and have not been tested on a Mac. The current beta (`v1.2.0-beta.1`) has no macOS archive.
:::

When a release publishes macOS archives (`BeagleTerm-osx-arm64.tar.gz` for Apple silicon, `BeagleTerm-osx-x64.tar.gz` for Intel), they appear on the [releases page](https://github.com/standardbeagle/beagle-term-releases/releases). They require the .NET 10 runtime and run from a terminal, with no `.app` bundle, DMG, or self-update yet. Until a release includes macOS archives, you can [build from source](../guide/install/#build-from-source).

## bctl on its own

`bctl` ships inside the app and on every WSL or SSH host BeagleTerm deploys to, and BeagleTerm puts it on the `PATH` of its own terminals. Install it on its own only on a machine without the app.

On Linux or macOS:

```bash
curl -fsSL https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/install-beaglectl.sh | BEAGLECTL_VERSION=v1.2.0-beta.1 sh
```

The script downloads the binary for your OS and architecture, checks it against `SHA256SUMS`, and installs it to `~/.local/bin`. Set `BEAGLECTL_INSTALL_DIR` to install elsewhere. Keep `BEAGLECTL_VERSION` set: the script in `v1.2.0-beta.1` defaults to `releases/latest`, which returns 404 while every release is a beta.

Releases up to v1.2.0-beta.1 name the tool `beaglectl`; later releases ship it as `bctl` (`install-bctl.sh`, `bctl-<os>-<arch>`), with a `beaglectl` link for scripts that still use the old name.

Individual binaries for `v1.2.0-beta.1`:

| Platform | Binary |
| --- | --- |
| Linux x64 | [`beaglectl-linux-amd64`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/beaglectl-linux-amd64) |
| Linux ARM64 | [`beaglectl-linux-arm64`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/beaglectl-linux-arm64) |
| macOS Intel | [`beaglectl-darwin-amd64`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/beaglectl-darwin-amd64) |
| macOS Apple silicon | [`beaglectl-darwin-arm64`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/beaglectl-darwin-arm64) |
| Windows x64 | [`beaglectl-windows-amd64.exe`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/beaglectl-windows-amd64.exe) |

With Go 1.22 or later:

```bash
go install github.com/standardbeagle/beagle-term/tools/bctl@latest
```

`@latest` builds the newest commit on the default branch, not a release tag.

## Verify the download

Every release includes [`SHA256SUMS`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/SHA256SUMS) covering all archives, installers, and `bctl` binaries.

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
