<!-- Release notes template. The release job replaces {{VERSION}} and {{WIN}} (`win`, or `beta-win` for a
     prerelease: the Windows asset names carry the channel), drops the <macos> blocks when the release has no
     macOS archives, and puts this above the generated notes. Keep the platform labels in step with
     site/src/content/docs/guide/install.md. -->
## Install

One line, no admin rights, no prerequisites:

```bash
# Linux x64 and macOS
curl -fsSL https://raw.githubusercontent.com/standardbeagle/beagle-term/main/scripts/install.sh | sh
```

```powershell
# Windows 11 x64 (PowerShell 5.1 or 7)
irm https://raw.githubusercontent.com/standardbeagle/beagle-term/main/scripts/install.ps1 | iex
```

The installers pick the newest release; to install this one, use the copies attached to it
(`.../releases/download/v{{VERSION}}/install.sh | sh -s -- --version v{{VERSION}}`).

| Platform | Asset | Status |
|---|---|---|
| Windows 11 x64 | `BeagleTerm-{{WIN}}-Setup.exe` (per-user, updates itself) or `BeagleTerm-{{WIN}}-Portable.zip` (unzip and run) | Supported |
| Linux x64 | `BeagleTerm-linux-x64.tar.gz`, self-contained (needs WebKitGTK 4.1, which most desktops have) | Supported |
<macos>
| macOS, Apple silicon / Intel | `BeagleTerm-osx-arm64.tar.gz` / `BeagleTerm-osx-x64.tar.gz`, self-contained | **Preview**: unsigned, not notarized |
</macos>

The Windows installer is not signed with Authenticode yet, so SmartScreen warns when a browser downloaded it (`install.ps1` downloads it without that prompt and checks it against `SHA256SUMS`). The update feed is signed. On Linux and macOS, running the install line again upgrades.
<macos>

**macOS is a preview.** The app is not signed with an Apple Developer ID or notarized yet. `install.sh` clears the quarantine flag for you; if you unpack the archive by hand after a browser download, run `xattr -dr com.apple.quarantine ~/.local/opt/BeagleTerm` once.
</macos>

`bctl` (pronounced *beagle control*, or *B control*; formerly `beaglectl`) on its own, any platform: `curl -fsSL https://github.com/standardbeagle/beagle-term-releases/releases/download/v{{VERSION}}/install-bctl.sh | BCTL_VERSION=v{{VERSION}} sh`. `SHA256SUMS` covers every asset.

Full instructions: [Install](https://dev.standardbeagle.com/beagle-term/guide/install/).
