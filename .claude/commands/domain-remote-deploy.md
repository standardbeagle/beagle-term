# Remote Deployment Domain Guide

You are working on BeagleTerm's remote session server deployment (WSL/SSH). Before making changes, review this checklist.

## Architecture Overview

The session server is auto-deployed to remote hosts during first connection:
1. **Probe**: Single shell call detects environment (dotnet version, arch, existing binary hash, socket status)
2. **Deploy**: Upload pre-built tar.gz, extract to `~/.beagle-term/`, set permissions
3. **Daemon Start**: Launch server in background, wait for Unix socket
4. **Bridge Attach**: Connect to daemon via `--attach` mode (stdin/stdout JSON-RPC)

## Key Files

- `src/BeagleTerm/Pty/Transport/WslConnection.cs` — WSL bootstrap (ProbeWslAsync, DeployAndStartDaemonAsync)
- `src/BeagleTerm/Pty/Transport/WorkspaceConnection.cs` — SSH bootstrap (ProbeSshAsync, DeployAndStartDaemonSshAsync)
- `src/BeagleTerm.Core/Utilities/ServerDeployment.cs` — locate embedded server binaries, version hashing
- `src/BeagleTerm.Core/Utilities/PsBashDeployment.cs` — PsBash module auto-install script
- `src/BeagleTerm.SessionServer/Program.cs` — server modes (--daemon, --local, --attach, --run)
- `src/BeagleTerm.SessionServer/StdioBridge.cs` — --attach mode stdio relay with auth
- `scripts/build.sh` — builds all variants, creates tars + hashes
- `scripts/deploy.sh` — development deployment to WSL/Windows

## Server Variants

Two build variants per platform:
- **Self-contained** (`linux-x64/`): Bundles .NET runtime, works anywhere, larger
- **Framework-dependent** (`linux-x64-fd/`): Smaller, requires .NET 10+ on remote

Selection: if `dotnet --list-runtimes` shows a `Microsoft.NETCore.App 10.x` runtime (the SDK version proves nothing) AND FD binaries exist, use FD. Otherwise self-contained.

## Remote Paths

- **Per instance** (`RemoteHostLayout` owns every path below; never hand-write them). The paths
  shown are the DEFAULT instance's (the installed app). A named instance — `dev` (dev backend),
  `e2e` (E2E) — uses `~/.beagle-term-<name>/`, a `beagle-term-<name>` socket directory,
  `~/.beagle-term-<name>.deploy.lock`, and launches the daemon/relay with `env BEAGLETERM_INSTANCE=<name>`.
- Server directory: `~/.beagle-term/`
- Binary: `~/.beagle-term/workspace-server` (apphost) or `~/.beagle-term/BeagleTerm.SessionServer.dll`
- Socket: `$XDG_RUNTIME_DIR/beagle-term/session-server.sock` (fallback: `/tmp/beagle-term-$(id -un)/session-server.sock`)
- PID file: `{socket_dir}/session-server.pid`
- Auth key: `{socket_dir}/session-server.sock.key`
- Version hash: `~/.beagle-term/.version` (SC) or `~/.beagle-term/.version-fd` (FD)
- Daemon log: `~/.beagle-term/server.log` (`~/.beagle-term-<name>/server.log` for a named instance;
  `RemoteHostLayout.ServerLogPath`). A redeploy clears the directory but keeps `*.log`.
- PsBash module: `~/.local/share/powershell/Modules/PsBash/0.1.0/`

## Pre-Change Checklist

- [ ] Read the target file(s) before modifying
- [ ] Deploy scripts are shell commands — test on both bash and sh
- [ ] Version hash comparison determines if deploy is needed (SHA256 of SessionServer.dll)
- [ ] Stale socket cleanup: check PID validity before reusing socket
- [ ] Kill existing daemon via PID file (not pkill -f, avoids self-kill)
- [ ] Socket wait loop: 20 iterations x 0.5s = 10s timeout
- [ ] PsBash auto-install uses curl + unzip (no pwsh needed during bootstrap)
- [ ] PsBash install is idempotent (checks PsBash.psd1 existence before downloading)
- [ ] Pre-built tars preferred over runtime tar creation (scripts/build.sh creates them)
- [ ] SSH deploy uploads via SFTP, WSL deploy uses wslpath for tar access

## Probe Script Pattern

Single shell call that outputs key=value pairs:
```bash
echo "DOTNET_VERSION=<10.x runtimes from dotnet --list-runtimes, comma-joined, else MISSING>"
echo "ARCH=$(uname -m)"  # SSH only
echo "SHELL=$SHELL"       # WSL only
echo "VERSION_SC=$(cat ~/.beagle-term/.version 2>/dev/null || echo MISSING)"
echo "BINARY=EXISTS" or "BINARY=MISSING"
echo "SOCKET=RUNNING" or "SOCKET=STOPPED"
```

## Deploy Script Pattern

```bash
# 1. Socket path setup
_BD="${XDG_RUNTIME_DIR:+${XDG_RUNTIME_DIR}/beagle-term}"
_BD="${_BD:-/tmp/beagle-term-$(id -un)}"
SOCK="$_BD/session-server.sock"

# 2. Kill existing daemon via PID
_PID=$(cat "${SOCK%.sock}.pid" 2>/dev/null)
[ -n "$_PID" ] && kill "$_PID" 2>/dev/null

# 3. Extract server binary
tar xzf archive.tar.gz -C ~/.beagle-term
chmod +x ~/.beagle-term/workspace-server

# 4. Install PsBash from PSGallery
# (PsBashDeployment.GetInstallScript() output)

# 5. Start daemon
setsid ~/.beagle-term/workspace-server --daemon < /dev/null > /dev/null 2>&1 &
# Wait for socket (10s timeout)
```

## Testing Requirements

- Test probe script parsing (ParseSshProbeResult, ParseWslProbeResult)
- Test version hash comparison (deploy needed vs skip)
- Test stale socket cleanup logic
- Test PsBash install script idempotency
- WSL tests require Windows host; SSH tests require Docker fixture (global-setup.ts)
- Mock Claude for E2E: `BEAGLE_CLAUDE_PATH="node tests/playwright/fixtures/mock-claude.js"`

## Common Pitfalls

- Using pkill -f during deploy can kill the current process (use PID file kill instead)
- Not cleaning up temp tars in dev mode (runtime-generated fallback)
- Forgetting wslpath conversion for Windows paths passed to WSL
- Socket wait loop too short — daemon startup on slow hosts can take >5s
- PsBash curl download needs -L (follows redirects) and -s (silent)
- unzip exclusion patterns need escaping: `\\[Content_Types\\].xml`
