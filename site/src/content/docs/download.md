---
title: Download BeagleTerm
description: Download BeagleTerm for Windows 11 x64 or Linux x64, verify the SHA-256 checksums, and get past the SmartScreen warning the first time you run the installer.
head:
  - tag: title
    content: Download BeagleTerm for Windows 11 x64 and Linux x64
---

BeagleTerm runs your shells, builds, and coding agents in a background session server, so they keep going when you close the window. The current release is the beta [v1.2.0-beta.3](https://github.com/standardbeagle/beagle-term-releases/releases/tag/v1.2.0-beta.3) on [standardbeagle/beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases/releases), and there's no stable release yet.

If you just want to get running, the [one-line installer](../guide/install/#install-with-one-line) is the shortest path. To pick a package and check its SHA-256 hash yourself, jump to [Windows](#windows), [Linux x64](#linux-x64), [macOS (preview)](#macos-preview), or [bctl on its own](#bctl-on-its-own).

## Windows

Both Windows 11 x64 packages contain the same build: BeagleTerm, `bctl` to drive terminals from scripts, the optional `beagle-web` host to reach sessions from a phone, and the plugin that connects coding agents to BeagleTerm.

| Asset | What it does |
| --- | --- |
| [`BeagleTerm-beta-win-Setup.exe`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.3/BeagleTerm-beta-win-Setup.exe) | Installs BeagleTerm per user into `%LOCALAPPDATA%\BeagleTerm` and adds Start Menu and Desktop shortcuts. Needs no admin rights for BeagleTerm's own files. |
| [`BeagleTerm-beta-win-Portable.zip`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.3/BeagleTerm-beta-win-Portable.zip) | The app in a folder, without running an installer; needs the [.NET 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (x64) installed first. |

If the .NET 10 runtime is missing, `Setup.exe` asks first, then downloads and runs Microsoft's machine-wide installer (the one-line installer runs `Setup.exe` silently, so that question isn't asked). Expect Windows to ask for administrator approval for that step; in the next beta, the Windows packages carry the runtime and this requirement goes away.

After downloading either package:

1. [Verify the download](#verify-the-download) against `SHA256SUMS`.
2. Run `Setup.exe`, or unzip the portable archive to any writable location and run `BeagleTerm.exe` (for the portable archive, the .NET 10 runtime must be installed first); if Windows SmartScreen appears, see [Why Windows SmartScreen warns](#why-windows-smartscreen-warns).
3. If you used `Setup.exe`, start BeagleTerm from the Start Menu or Desktop shortcut.

Both packages check the signed release feed automatically and download an update only when you ask; in this beta, a downloaded update also installs the next time you start BeagleTerm. Applying an update stops the local session server, so local programs end. BeagleTerm then restarts from the beginning any builds, tests, and dev servers whose folder it knows, so let scripts that mustn't run twice finish first. The next beta normally keeps the session server running; see [Auto-update](../guide/reference/auto-update/).

Windows asset names carry the release channel: beta releases (`vX.Y.Z-beta.N`) ship `BeagleTerm-beta-win-*` and follow the beta channel, and stable releases will ship `BeagleTerm-win-Setup.exe` and `BeagleTerm-win-Portable.zip`. BeagleTerm isn't on winget yet.

<!-- NEEDS SOURCE: winget package listing date (winget manifests are produced only for stable tags in .github/workflows/release.yml; the package is not listed yet) -->

## Linux x64

### Prerequisites

BeagleTerm's desktop window uses WebKitGTK 4.1 and `libnotify`. Install those packages first (these are the commands the installer uses):

- **Ubuntu 24.04 or Debian 13:** `sudo apt install libwebkit2gtk-4.1-0 libnotify4`
- **Fedora:** `sudo dnf install webkit2gtk4.1 libnotify`

You don't need to install .NET separately, because the archive carries the .NET runtime and the ASP.NET Core runtime for `beagle-web`.

### Unpack and run

The archive includes `bctl`, `beagle-web`, and the agent plugin. Download [`BeagleTerm-linux-x64.tar.gz`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.3/BeagleTerm-linux-x64.tar.gz), or fetch it with `curl`:

```bash
curl -fsSLO https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.3/BeagleTerm-linux-x64.tar.gz
```

[Verify the download](#verify-the-download), then unpack it under `~/.local/opt` and start BeagleTerm:

```bash
mkdir -p ~/.local/opt && tar xzf BeagleTerm-linux-x64.tar.gz -C ~/.local/opt
~/.local/opt/BeagleTerm/BeagleTerm
```

Linux doesn't self-update yet. BeagleTerm notifies you when a newer release exists, and the [one-line installer](../guide/install/#install-with-one-line) handles the upgrade for you. To upgrade by hand, choose **Close all** in the ≡ menu (this ends local work), remove `~/.local/opt/BeagleTerm`, and unpack the newer archive in its place. Unpacking over the old directory leaves files the newer version no longer ships. Your desktops, history, and settings live outside that directory and stay intact.

## macOS (preview)

:::caution[Preview]
macOS builds are an unsigned preview and aren't notarized.
:::

Download [`BeagleTerm-osx-arm64.tar.gz`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.3/BeagleTerm-osx-arm64.tar.gz) for Apple silicon or [`BeagleTerm-osx-x64.tar.gz`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.3/BeagleTerm-osx-x64.tar.gz) for Intel.

The [one-line installer](../guide/install/#install-with-one-line) creates `~/Applications/BeagleTerm.app` and clears the quarantine flag. If you unpack an archive by hand, BeagleTerm runs from a terminal with no `.app` bundle; there's no DMG and no self-update. [Verify the download](#verify-the-download) before running it, and see [macOS preview](../guide/install/#macos-preview) for the manual steps.

## bctl on its own

`bctl` drives terminals and background commands from a shell or script. It already ships inside the app and on every host BeagleTerm deploys to, so install it on its own only on a machine without the app.

On Linux or macOS, run the install script to download the binary for your OS and architecture, verify it against `SHA256SUMS`, and install it to `~/.local/bin`:

```bash
curl -fsSL https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.3/install-bctl.sh | BCTL_VERSION=v1.2.0-beta.3 sh
```

Set `BCTL_INSTALL_DIR` if you want it installed in another folder, and add `~/.local/bin` to your `PATH` if `bctl` isn't found afterwards. Leave out `BCTL_VERSION` to pick the newest release, betas included. Because `v1.2.0-beta.1` named the tool `beaglectl`, the script turns an existing `beaglectl` it installed in the same folder into a link to `bctl`.

On Windows, or if you'd rather download and check a binary by hand, pick the `v1.2.0-beta.3` binary for your platform:

| Platform | Binary |
| --- | --- |
| Linux x64 | [`bctl-linux-amd64`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.3/bctl-linux-amd64) |
| Linux ARM64 | [`bctl-linux-arm64`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.3/bctl-linux-arm64) |
| macOS Intel | [`bctl-darwin-amd64`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.3/bctl-darwin-amd64) |
| macOS Apple silicon | [`bctl-darwin-arm64`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.3/bctl-darwin-arm64) |
| Windows x64 | [`bctl-windows-amd64.exe`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.3/bctl-windows-amd64.exe) |

On Linux or macOS, [verify the download](#verify-the-download) and install the binary as `bctl` (swap in the filename from the table for another platform):

```bash
mkdir -p ~/.local/bin
install -m 755 bctl-linux-amd64 ~/.local/bin/bctl
```

On Windows, [verify the download](#verify-the-download) first, then save `bctl-windows-amd64.exe` in a folder on your `PATH` (rename it to `bctl.exe` if you want to run it as `bctl`).

If you have Go 1.22 or later and want to build from source instead, install `bctl` with Go:

```bash
go install github.com/standardbeagle/beagle-term/tools/bctl@latest
```

This builds the newest code on `main`, not the `v1.2.0-beta.3` release.

## Verify the download

Before you run an installer, archive, or standalone `bctl` binary, check its SHA-256 hash against [`SHA256SUMS`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.3/SHA256SUMS), which covers every asset in the release.

On Windows PowerShell, download `SHA256SUMS` into the same folder as your file with `curl.exe` (`curl` in PowerShell 5.1 is a different command):

```powershell
curl.exe -fsSLO https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.3/SHA256SUMS
```

Open `SHA256SUMS`, copy the hash on your file's line, and put it in place of `<hash from SHA256SUMS>` below (swap in `.\BeagleTerm-beta-win-Portable.zip` or `.\bctl-windows-amd64.exe` for those files):

```powershell
(Get-FileHash .\BeagleTerm-beta-win-Setup.exe -Algorithm SHA256).Hash -eq '<hash from SHA256SUMS>'
```

A match prints `True` (case doesn't matter).

On Linux or macOS, download `SHA256SUMS` into the same folder as your file:

```bash
curl -fsSLO https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.3/SHA256SUMS
```

On Linux, check any files you've downloaded in that folder with `sha256sum`:

```bash
sha256sum --ignore-missing -c SHA256SUMS
```

On macOS, which ships `shasum` rather than `sha256sum`, use:

```bash
shasum -a 256 --ignore-missing -c SHA256SUMS
```

A matching file prints your filename followed by `OK`. If `shasum` doesn't recognize `--ignore-missing`, run `shasum -a 256 <filename>` and compare the output with that file's line in `SHA256SUMS`.

If the hash doesn't match or your file isn't listed, don't run it. Delete the file, download both it and `SHA256SUMS` again from the same release, and repeat the check.

## Why Windows SmartScreen warns

The Windows installer isn't signed with Authenticode yet, so Windows SmartScreen may warn you the first time you run it (make the same checks if it warns on the portable app). Before you click through, check that the file came from the [releases page](https://github.com/standardbeagle/beagle-term-releases/releases) and that its [SHA-256 hash matches](#verify-the-download). If the SmartScreen dialog appears, select **More info**, then **Run anyway**.

<!-- SCREENSHOT: smartscreen-more-info.png | Windows SmartScreen dialog with "More info" expanded showing "Run anyway" for BeagleTerm-beta-win-Setup.exe, 1280x720 clean Windows 11 VM -->

Updates are protected separately: the update feed carries an ECDSA P-256 / SHA-256 detached signature that the app checks against a pinned public key; see [Auto-update](../guide/reference/auto-update/). If you'd rather run only a binary you built yourself, [build from source](../guide/install/#build-from-source).

## Next steps

1. Open BeagleTerm and run `Get-Location` in the first tab (the default prompt supports PowerShell on Windows and Linux); if it prints your current folder, your shell is running. See the full [install steps](../guide/install/) for optional pieces and source builds.
2. Run [your first session](../guide/first-session/) to connect a WSL or SSH host, close the window, and see your work come back.
3. Read [Limitations](../guide/reference/limitations/) for what BeagleTerm doesn't do yet.
4. See every release on the [releases page](https://github.com/standardbeagle/beagle-term-releases/releases).

:::note[Links name the beta for now]
GitHub's `releases/latest` link skips prereleases, so while every release is a beta it returns 404. The download links on this page name `v1.2.0-beta.3` until the first stable release, when they move to `releases/latest/download/`.
:::
