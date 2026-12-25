---
paths:
  - "src/**/*.csproj"
  - "scripts/build*.sh"
  - "scripts/publish-*"
  - "scripts/install-*"
  - "scripts/push-windows.sh"
  - "scripts/deploy-cache.sh"
  - "scripts/verify-package.ps1"
---

# Building, packaging and installing

**A published app needs `BeagleTerm.SessionServer.dll` next to its binary.**
`LocalSessionBridge.FindServerBinary()` probes `AppContext.BaseDirectory`; its other probe
is a dev-tree path that does not exist in an install, and the "falling back to in-process"
branch does NOT yield a working bridge — every local session fails with *"Local SessionServer
bridge is not available"* while the window still opens. `scripts/build.sh` and
`scripts/publish-windows.ps1` both publish the local server into each app dir, and
`scripts/verify-package.ps1` fails the build if it is absent. The
`session-server/<rid>{,-fd}` directories are a different thing — payloads pushed to
WSL/SSH hosts, not the local daemon.

**`tman push-win` is built to be quick, and stays honest about freshness.** `scripts/build.sh` runs
the frontend, both session-server payloads and the app side by side, and `push-windows.sh` turns on a
build cache (`scripts/deploy-cache.sh`, `~/.cache/beagle-build`, `BEAGLE_BUILD_CACHE=off` to build
everything): the frontend bundle and the Linux payloads are reused only when the content of every
input, tracked or not, is unchanged, and each restored file is checked against the entry's manifest.
Releases never use it. A project the session server starts to reference, or a file it links from
outside those projects, goes into `DEPLOY_PAYLOAD_INPUTS`; `scripts/tests/deploy-cache.test.sh` fails
when one is missing. A reused payload is stamped with the last commit that changed its inputs, so a
change to the window alone leaves the payload hash, and every remote daemon, as it was. The push
compares files by size and a time made from their content, so it sends only what changed. Run it on
a fleet runner under one `--name` (`tablet-deploy`), whose worktree keeps bin/obj warm.
`push-windows.sh --build-only` builds and verifies without touching a machine, and every `==>` line
carries the seconds since the start.

**`dotnet publish` does not clean its output**, so a stale package ships silently. Both
publish paths `rm -rf` the output dir first; this is how six-month-old session servers got
into a "fresh" build.

**The Windows install swaps directories, and replaces files in place only when it must.**
`install-windows.ps1` stages and verifies `<app>.new`, then renames the install aside and the stage
in. On a tablet that rename was refused on every deploy with every BeagleTerm process stopped, no
file held and every subdirectory renamable: something the account cannot see (Defender, the
indexer, a SYSTEM service) held the directory ITSELF. When the move is refused, nothing runs from
the directory and no file in it is open, the install replaces files in place: each overwritten or
removed file goes to `<app>.rollback-<stamp>` first, every step is journaled before it is taken,
the result is checked (count, sizes, `verify-package.ps1`), and any failure puts every touched file
back. A rollback directory still marked `in-progress` (a killed run) is restored by the next install
before anything else; any other is deleted. The output says which path ran and the move's real
exception. Launchers never start the GUI or the web host in the install directory, and the
processes leave it at start-up (`LaunchDirectory`): every child inherits the working directory,
and one inside the install pins it.

**The FD and SC session-server flavors must not share `bin`/`obj`.** Both publish for
`linux-x64`, so by default they build into the same `bin/<cfg>/net10.0/linux-x64/`, and the
SDK's deps.json generator is incremental on inputs that do not include `SelfContained` — the
second publish ships the first flavor's `BeagleTerm.SessionServer.deps.json`. An FD payload
carrying the SC file lists runtime pack assets, so the host looks for `libcoreclr.so` beside the
app and every WSL/SSH FD daemon dies at startup with *"Could not resolve CoreCLR path"* while
every Windows build is green (and `dotnet --version` on the host looks fine, so the SC fallback
is never chosen). The three publish sites (`BeagleTerm.csproj`, `scripts/build.sh`,
`scripts/build-session-server-payloads.sh`) pin the FD flavor's `OutputPath` /
`IntermediateOutputPath` to `…/linux-x64-fd/` and fail if the FD deps.json mentions
`runtimepack`. Diagnose a dead FD daemon with `DOTNET_HOST_TRACE=1 dotnet …SessionServer.dll`:
the tell is `is_framework_dependent=0` while the runtimeconfig says framework-dependent.
