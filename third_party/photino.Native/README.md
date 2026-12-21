# Photino.Native, patched (win-x64)

`win-x64/Photino.Native.dll` is upstream Photino.Native with two fixes, built from source. It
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
| Patches | `0001-SendWebMessage-frees-its-UTF-16-copy.patch`, `0002-Invoke-notifies-its-waiter-under-the-lock.patch` |
| Toolset | MSVC v142, Windows SDK 10.0.19041.0, Release x64, static CRT (upstream's settings) |
| SHA256 of the DLL | `7be7bd06b2f41b1592aa1dd7bf0d2e147d28e54f0af14ce68f2a344eb1c1576c` |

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

## The crash at Invoke

`Photino::Invoke` posts work to the window's thread and waits on a condition variable that lives on its
own stack. The window's thread set `isCompleted` under a lock, released the lock, and only then called
`notify_one()`. A caller that took the lock in between saw `isCompleted`, returned, and reused that stack, so
`notify_one()` read whatever was there: an access violation that ends the app. Every batch of messages
to the page goes through `Invoke`, so it could happen at any time, not only at closing.

.NET ends the process for the fault, so Windows names `coreclr.dll` as the faulting module, with
`Photino_WaitForExit` on the managed stack. A crash dump of the installed app has the real one:
`notify_one()` called from the window procedure, on another thread's reused stack.

The patch calls `notify_one()` before the lock is released: the caller cannot return until the window's
thread is done with its stack. It is upstream issue 185 and the change of upstream pull request 187, which was
open on 2026-12-20; 4.0.22 was still the latest release. Linux has the same fault (upstream issue 186), and BeagleTerm ships
the package's own binary there.

`invoke-close-test.cs` closes a window while eight threads send work to it, each time in its own
process. The fault needs a thread to be paused between two instructions, so the test holds threads
at the two places that matter:

```powershell
dotnet run third_party/photino.Native/invoke-close-test.cs                      # the DLL here
dotnet run third_party/photino.Native/invoke-close-test.cs -- <other DLL> 20    # another build, 20 rounds
```

| Windows 11, 8 threads | Upstream 4.0.22 plus patch 0001 | With patch 0002 |
|---|---|---|
| threads held, 1-second rounds | 19 of 20 crashed | 0 of 100 |
| normal timing (`hold` 0), 30-second rounds | 3 of 10 crashed | 0 of 20 crashed |

## Rebuilding

```powershell
pwsh third_party/photino.Native/build-win.ps1
```

It downloads the pinned commit and its two native NuGet packages (WebView2, WIL), applies every
`*.patch` here in name order, builds with the newest MSBuild that has the MSVC x64 toolset, and
writes `win-x64/Photino.Native.dll`. Run `invoke-close-test.cs`, put the new SHA256 in the table above, and commit the DLL
with whatever changed.

## Upgrading Photino

The targets file fails the build when `Photino.Native` resolves to any version other than
`PatchedPhotinoNativeVersion`. On an upgrade: check whether upstream's `SendWebMessage` still calls
`ToUTF16String`, and whether `WM_USER_INVOKE` still notifies after it releases the lock. Drop the patch of whichever is
fixed. If one is left, update the tag, commit and version (here, in `build-win.ps1` and in
the targets), rebuild, and rerun the measurement and the test. If both are fixed, delete this directory, the
import, and the check in `scripts/verify-package.ps1`.
