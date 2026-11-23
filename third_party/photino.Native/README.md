# Photino.Native, patched (win-x64)

`win-x64/Photino.Native.dll` is upstream Photino.Native with one fix, built from source. It
replaces the NuGet package's win-x64 binary in every build and publish of `BeagleTerm`
(`PatchedPhotinoNative.targets`, imported by `src/BeagleTerm/BeagleTerm.csproj`). Every other RID
keeps the package's own binary.

Apache-2.0, © the Photino authors. `LICENSE` in this directory is the upstream file, unmodified.

## Provenance

| | |
|---|---|
| Upstream | https://github.com/tryphotino/photino.Native |
| Tag | `v4.0.22` (the version `Photino.NET` 4.0.16 resolves) |
| Commit | `3ba4b937d6337b5c58344445db08a5a9a63f07c8` |
| Patches | `0001-SendWebMessage-frees-its-UTF-16-copy.patch` |
| Toolset | MSVC v142, Windows SDK 10.0.19041.0, Release x64, static CRT (upstream's settings) |

## The leak

`Photino::SendWebMessage` converts each message with `ToUTF16String`, which allocates a
`std::wstring` with `new` and returns its buffer; nothing frees it. Every message the GUI sends the
page leaked a UTF-16 copy of itself, two bytes a character. Everything the backend tells the page
goes through it: PTY output, replies, `rpc:progress` heartbeats, bridge notifications.

What it looked like: the installed app's `[UiProbe] memory:` lines showed private memory climbing
from 70 MB to 4.8 GB over two days, 60–280 MB an hour depending on how much terminal output was
flowing, while the GC heap stayed at 10–15 MB and handles and threads stayed flat. The working set
fell back to ~200 MB at times because the leaked copies were written once and never touched again.

Measured with a minimal Photino window sending 1000 messages of 100,000 characters (190 MB of
UTF-16): the stock binary grew private memory by 191 MB; the patched one by nothing, with all 1001
messages delivered and a non-ASCII message round-tripped intact.

The patch converts into a local `std::wstring` instead; `PostWebMessageAsString` copies its
argument before it returns. `ToUTF16String` still leaks in the constructor, `SetTitle`,
`NavigateToString`/`NavigateToUrl` and `ShowNotification`, each called once or rarely, so they are
left as upstream has them.

## Rebuilding

```powershell
pwsh third_party/photino.Native/build-win.ps1
```

It downloads the pinned commit and its two native NuGet packages (WebView2, WIL), applies every
`*.patch` here in name order, builds with the newest MSBuild that has the MSVC x64 toolset, and
writes `win-x64/Photino.Native.dll`. Commit the DLL with whatever changed.

## Upgrading Photino

The targets file fails the build when `Photino.Native` resolves to any version other than
`PatchedPhotinoNativeVersion`. On an upgrade: check whether upstream's `SendWebMessage` still calls
`ToUTF16String`. If it does, update the tag, commit and version (here, in `build-win.ps1` and in
the targets), rebuild, and rerun the measurement. If it does not, delete this directory, the
import, and the check in `scripts/verify-package.ps1`.
