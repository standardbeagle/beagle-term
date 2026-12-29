# Session Server Deployment Topology

BeagleTerm ships two pre-built variants of `BeagleTerm.SessionServer` for remote deployment.
The correct variant is selected automatically at connect time based on whether the remote host
has a compatible .NET runtime.

## Two Deployment Paths

| Variant | Local payload | Remote requirement | Binary invoked |
|---|---|---|---|
| Framework-dependent (FD) | `session-server/linux-x64-fd` | .NET 10 runtime (10.x) discoverable on the remote host's `PATH` or in a standard installation directory | `dotnet ~/.beagle-term/BeagleTerm.SessionServer.dll` |
| Self-contained (SC) | `session-server/linux-x64` | None | `~/.beagle-term/workspace-server` |

**FD** is a smaller build that requires a .NET 10 runtime (10.x) on the remote host; a host with
only .NET 11+ gets the self-contained build. It ships only managed assemblies
(`BeagleTerm.SessionServer.dll` and dependencies); the native apphost is absent.

**SC** bundles the .NET runtime and all dependencies into a single tar. It works on any
Linux host regardless of installed software but is larger on disk.

Both variants target `linux-x64` today. `linux-arm64` support follows the same pattern once
the build scripts produce arm64 tars.

## Probe Logic

On every connect, `WorkspaceConnection.ProbeSshAsync` runs a single SSH exec call that collects
all bootstrap-relevant information in one round trip:

```bash
# Detect architecture
echo "ARCH=$(uname -m)"

# Find dotnet — checks PATH and common install locations
_DOTNET=$(command -v dotnet 2>/dev/null \
  || ls /usr/local/bin/dotnet /usr/bin/dotnet /usr/share/dotnet/dotnet 2>/dev/null | head -1 \
  || true)
[ -n "$_DOTNET" ] && echo "DOTNET_PATH=$_DOTNET" || echo "DOTNET_PATH=MISSING"
# Installed Microsoft.NETCore.App 10.x runtimes, comma-joined (not the SDK version: a newer
# SDK says nothing about whether a 10 runtime is installed)
_DNRT=$([ -n "$_DOTNET" ] && "$_DOTNET" --list-runtimes 2>/dev/null | grep '^Microsoft[.]NETCore[.]App 10[.]' | awk '{print $2}' | paste -sd, -)
echo "DOTNET_VERSION=${_DNRT:-MISSING}"

echo "HOME=$HOME"

# Read stale-binary version stamps
echo "VERSION_SC=$(cat ~/.beagle-term/.version    2>/dev/null || echo MISSING)"
echo "VERSION_FD=$(cat ~/.beagle-term/.version-fd 2>/dev/null || echo MISSING)"

# Check binary presence and socket liveness (with stale-socket cleanup)
...
echo "BINARY=EXISTS|MISSING"
echo "SOCKET=RUNNING|STOPPED"
```

Checking both `command -v dotnet` and the common install paths
(`/usr/local/bin/dotnet`, `/usr/bin/dotnet`, `/usr/share/dotnet/dotnet`) handles hosts where
dotnet is installed but not on the SSH session PATH.

## Variant Selection

`ServerDeployment.IsDotNetCompatible(versionOutput)` decides which variant to use. It returns
`false` when `versionOutput` is blank or `"MISSING"`; otherwise it splits a comma-separated list
of runtimes:

- Returns `true` only when an entry has major version 10.
- Accepts build-metadata suffixes (`10.0.100+abc`) and rejects a pre-release of `10.0.0` (`10.0.0-preview` returns `false`).
- Returns `false` for `"MISSING"`, empty output, or unparseable strings.

When `IsDotNetCompatible` returns `true`, `BootstrapAsync` calls
`FindEmbeddedServerDir(rid, frameworkDependent: true)` to locate the FD build and sets the
`_useFd` flag. Otherwise it falls back to `FindEmbeddedServerDir(rid)` for the SC build.

## The `_useFd` Flag and `RemoteServerCommand`

`WorkspaceConnection._useFd` is set during bootstrap and controls `RemoteServerCommand`:

```csharp
private string RemoteServerCommand => _useFd
    ? $"{_dotnetPath ?? "dotnet"} ~/{RemoteServerDir}/{RemoteServerDll}"
    : RemoteServerPath;
```

Where:
- `RemoteServerDir` = `.beagle-term`
- `RemoteServerDll` = `BeagleTerm.SessionServer.dll`
- `RemoteServerPath` = `~/.beagle-term/workspace-server`

FD path uses the explicit dotnet binary path found during the probe (stored in `_dotnetPath`),
falling back to the bare `dotnet` name if the probe path is unavailable.  The native apphost
is not used for FD because it resolves the runtime relative to its own directory rather than
the system-installed .NET.

`RemoteServerCommand` is used in two places:
1. `DeployAndStartDaemonSshAsync` — the `nohup ... --daemon` launch line.
2. `StartBridgeAsync` — the `... --attach` exec channel command.

## Stale-Binary Detection

Each variant tracks its deployed version in a separate stamp file on the remote host:

| Variant | Stamp file |
|---|---|
| SC | `~/.beagle-term/.version` |
| FD | `~/.beagle-term/.version-fd` |

The local app ships a pre-computed SHA-256 hash alongside each tar at
`session-server/{rid}[-fd].hash`.  On connect, `BootstrapAsync` compares:

- **Remote hash**: read from the appropriate stamp file by the probe script.
- **Local hash**: read from `ReadEmbeddedVersionHash(rid, useFd)`, with a runtime fallback
  (`ComputeHashFallback`) if the `.hash` file is absent (dev builds). Both hash the whole payload
  (a manifest of every file, excluding `.pdb` files).

If the hashes differ (`remoteHash != localHash`), `needsDeploy = true`: the new payload is staged,
verified, and swapped in (a failed upgrade keeps the old server). A live upgrade that interrupts
nothing can proceed without confirmation. When BeagleTerm asks for confirmation, declining keeps the
existing server. Set `BEAGLE_UPGRADE_ASK=always` to require confirmation for every upgrade of a
running server.  If hashes match and the daemon socket is
alive, the connect completes with a single SSH probe call — no upload, no restart.

During an SSH upload the connection shows the megabytes sent, the total and the percentage. A WSL distro reads the
payload from the Windows disk, so nothing is uploaded there.

The two stamp files are independent.  Switching a host from SC to FD (or vice versa) results in
a mismatch on the newly selected stamp file, triggering a redeploy.

### An SSH update sends only what changed

An SSH host that already has an install is asked which contents it holds: it hashes the payload's files there and then. The
app sends an archive of the missing contents, the host copies the rest from its install into the staging directory, and the
whole set must hash to the payload's version hash before the usual swap. The install is only read. When the set can't be
put together or proven, when the host has no `sha256sum` or `shasum`, or when at least 80 % of the archive would be sent
anyway, the whole archive is sent. A WSL distro always takes the whole archive, which it reads from the Windows disk.
Code: `ChangedFilesUpload.cs`; states: [changed-files-upload](../states/changed-files-upload.md).

### A host that keeps an early build

A window puts its own build on every host it connects to: when a host's stamp differs, the server there is upgraded live, or
the user is asked. A build tried out on one host would be replaced at the next connect. The file
`~/.beagle-term/.early-build` prevents that:

```
<the hash in the host's stamp file> <unix time at which this ends>
```

While it holds, a window on another build, older or newer, attaches to the running server as it is: no question, no upgrade, no
"older server" notice. The host's tag says "early build", its tooltip which build and until when, and the connection doctor names
it too. The mark holds only while all of this is true:

- it is a plain file of the connecting user with mode 0600, so nobody else on the host can set it;
- it names the installed build;
- that server is running. One that is down is replaced by the window's build, so an early build that crashes cannot keep a
  host unreachable;
- its time, by the host's clock, has not come and is at most 7 days away. A mark without a time is ignored.

The time is judged when a window connects: windows that are attached when it ends stay until their next connect.

It lies in the install directory, so any deploy removes it. Put it into the new build's directory before that is swapped in:
if it is written afterwards, a window that reconnects first can already have begun to put its own build back. Removing it by
hand ends it at the next connect.

Windows built before this mark existed do not know it and replace the build as before. An early framework-dependent build is
also replaced when the host's .NET can no longer run it. The rule is `ServerDeployment.Evaluate`; the state model is
[early-build-host](../states/early-build-host.md).

## Before the first install on an SSH host

After SSH login, BeagleTerm shows this card only if the helper is missing. It writes nothing and disconnects while you
choose. Rebuilding the host or deleting the helper brings the card back.

**Install helper and connect** sends the helper over SSH once per version, starts it and connects. This session server
runs from `~/.beagle-term` under your account without needing root or internet access. The helper, shells and programs
keep running across disconnects.

**Use plain SSH** sends nothing. Your `ssh` command opens the host's login shell in a tab. The shell ends on disconnect.
The card stays so you can install later.

**Switch to plain SSH** stops the transfer and does the same. The button disappears when the transfer finishes because
BeagleTerm then installs and starts the helper. For automated tests, `BEAGLE_AUTO_REPLACE_SERVER=1` sends the helper
without asking.

The rule is `RemoteConnectionBase.RequireInstallAllowedAsync`; the state model is [first-install](../states/first-install.md).

## Daemon Invocation

Both paths use `nohup ... --daemon` to start the daemon and wait for the Unix socket to appear:

```bash
# FD
nohup dotnet ~/.beagle-term/BeagleTerm.SessionServer.dll --daemon > "$_LOG" 2>&1 &

# SC
nohup ~/.beagle-term/workspace-server --daemon > "$_LOG" 2>&1 &
```

The socket lives at:
- `$XDG_RUNTIME_DIR/beagle-term/session-server.sock` when `XDG_RUNTIME_DIR` is set
- `/tmp/beagle-term-$(id -un)/session-server.sock` otherwise

The bootstrap script polls for the socket for up to 10 seconds and prints `RUNNING` on success or
`FAILED: <log snippet>` on timeout.

Attach uses `--attach` instead of `--daemon`:

```bash
dotnet ~/.beagle-term/BeagleTerm.SessionServer.dll --attach   # FD
~/.beagle-term/workspace-server --attach                       # SC
```

The attach process's stdin/stdout become the JSON-RPC transport channel.

## Build Artifacts

`scripts/build.sh` produces the following layout inside the app output directory:

```
session-server/
  linux-x64.tar.gz     # the SC build
  linux-x64.hash       # SHA-256 of the SC payload
  linux-x64.list       # its files: size, tab, path

  linux-x64-fd.tar.gz  # the FD build
  linux-x64-fd.hash    # SHA-256 of the FD payload
  linux-x64-fd.list
```

Each server is there once, packed. The list stands in for the unpacked folder: the room check adds up its sizes and an SSH
update asks the host for its paths. `scripts/verify-package.ps1` refuses a package that has the folder as well, that lacks
one of the three files, or whose list differs from the archive. A developer build has the folders
(`session-server/linux-x64/`, `session-server/linux-x64-fd/`) and no archive; the app packs one when it deploys.

The payloads are precompiled: BeagleTerm's own files, PowerShell and ps-bash ship as machine code (`Precompile.targets`), so
the first connect to a host doesn't wait for them to be compiled. That adds about 15 MB to either upload,
which is 12 seconds more at 10 Mbit/s, once per version and host. To build payloads without it, set
`BEAGLE_PRECOMPILE_PAYLOAD=off` for `scripts/build.sh` or `scripts/publish-windows.ps1`.

The `FindEmbeddedServerDir` helper looks for the three files, or for `BeagleTerm.SessionServer` (the apphost binary)
in the folder, and returns `null` if neither is there, causing a graceful fallback or an informative
error when no local binaries exist at all.

## Docker Fixture Topology

The E2E SSH fixtures use containers that cover both deployment paths:

| Port | SSH alias | .NET on host | Deployment path |
|---|---|---|---|
| 2232 | beagle-test-ssh | Yes | FD (`linux-x64-fd`) — host 2232, not 2222 (avoids a portproxy/service squatting 2222 on some dev hosts) |
| 2223 | beagle-test-ssh-password | Yes | FD |
| 2224 | beagle-test-ssh-multiauth | Yes | FD |
| 2225 | beagle-test-ssh-noserver | Yes | FD (no server pre-installed — tests no-server path) |
| 2226 | beagle-test-ssh-ed25519 | Yes | FD |
| 2227 | beagle-test-ssh-ecdsa | Yes | FD |
| 2228 | beagle-test-ssh-passphrase | Yes | FD |
| 2229 | beagle-test-ssh-nodotnet | No | SC (`linux-x64`) |
| 2230 | beagle-test-ssh-stock | No | none: a stock Ubuntu 26.04 without ICU, deployed to by the test |
| 2231 | beagle-test-ssh-away | Yes | FD (`answer-away-host.spec.ts` takes it off the network and back) |

Port 2229 is the only fixture without .NET, so every E2E run exercises the SC path end-to-end.
Ports 2232 + 2223-2228 and 2231 all have .NET installed and exercise the FD path.

## Related

- Source: `src/BeagleTerm/Pty/Transport/WorkspaceConnection.cs` — probe, bootstrap, `_useFd`, `RemoteServerCommand`
- Source: `src/BeagleTerm.Core/Utilities/ServerDeployment.cs` — `IsDotNetCompatible`, `FindEmbeddedServerDir`, `ReadEmbeddedVersionHash`
- Rule: `.claude/rules/deployment-topology.md` — Wenyan reference for AI agents (authoritative for code decisions)
- Fixtures: `tests/playwright/fixtures/ssh/setup.sh`
