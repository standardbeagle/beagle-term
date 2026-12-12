<!-- Release notes template. The release job replaces {{VERSION}} and {{WIN}} (`win`, or `beta-win` for a
     prerelease: the Windows asset names carry the channel), drops the <macos> blocks when the release has no
     macOS archives, and puts this above the generated notes. Keep the platform labels in step with
     site/guide/src/content/docs/install.md. -->
## Install

| Platform | Asset | Status |
|---|---|---|
| Windows 11 x64 | `BeagleTerm-{{WIN}}-Setup.exe` (per-user, updates itself) or `BeagleTerm-{{WIN}}-Portable.zip` (unzip and run) | Supported |
| Linux x64 | `BeagleTerm-linux-x64.tar.gz`, needs the .NET 10 runtime | Supported |
<macos>
| macOS, Apple silicon / Intel | `BeagleTerm-osx-arm64.tar.gz` / `BeagleTerm-osx-x64.tar.gz`, needs the .NET 10 runtime | **Preview**: unsigned, not notarized |
</macos>

The Windows installer is not signed with Authenticode, so SmartScreen warns on first install. The update feed is signed.
<macos>

**macOS is a preview.** The app is not signed with an Apple Developer ID or notarized, has no `.app` bundle and does not update itself. Download it with `curl`, which macOS does not quarantine:

```bash
curl -fsSLO https://github.com/standardbeagle/beagle-term-releases/releases/download/v{{VERSION}}/BeagleTerm-osx-arm64.tar.gz
mkdir -p ~/.local/opt && tar xzf BeagleTerm-osx-arm64.tar.gz -C ~/.local/opt
~/.local/opt/BeagleTerm/BeagleTerm
```

(`osx-x64` on an Intel Mac.) If a browser downloaded the archive, Gatekeeper refuses to start the app until you clear the quarantine: `xattr -dr com.apple.quarantine ~/.local/opt/BeagleTerm`.
</macos>

`beaglectl` on its own, any platform: `curl -fsSL https://github.com/standardbeagle/beagle-term-releases/releases/download/v{{VERSION}}/install-beaglectl.sh | BEAGLECTL_VERSION=v{{VERSION}} sh`. `SHA256SUMS` covers every asset.

Full instructions: [Install](https://github.com/standardbeagle/beagle-term/blob/main/site/guide/src/content/docs/install.md).
