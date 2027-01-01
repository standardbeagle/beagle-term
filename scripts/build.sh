#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
PROJECT="$REPO_ROOT/src/BeagleTerm/BeagleTerm.csproj"
SESSION_SERVER="$REPO_ROOT/src/BeagleTerm.SessionServer/BeagleTerm.SessionServer.csproj"
# The optional web host add-on (beagle-web). BEAGLE_NO_WEB=1 leaves it out; the package is complete without it.
WEB_HOST="$REPO_ROOT/src/BeagleTerm.Web/BeagleTerm.Web.csproj"
PTY_HOST="$REPO_ROOT/src/BeagleTerm.PtyHost/BeagleTerm.PtyHost.csproj"
PUBLISH_DIR="$REPO_ROOT/publish"
# shellcheck source=deploy-steps.sh
. "$REPO_ROOT/scripts/deploy-steps.sh"
# shellcheck source=deploy-cache.sh
. "$REPO_ROOT/scripts/deploy-cache.sh"
CONFIGURATION="${1:-Release}"

RIDS=(linux-x64 win-x64 osx-x64 osx-arm64)
# Session server only targets Unix platforms (runs inside WSL/SSH remotes)
SERVER_RIDS=(linux-x64 osx-x64 osx-arm64)
# Narrow a build to what one target needs, e.g. BEAGLE_RIDS=win-x64 BEAGLE_SERVER_RIDS=linux-x64
# for a Windows app that deploys to Linux hosts (scripts/push-windows.sh).
if [ -n "${BEAGLE_RIDS:-}" ]; then read -r -a RIDS <<< "$BEAGLE_RIDS"; fi
if [ -n "${BEAGLE_SERVER_RIDS:-}" ]; then read -r -a SERVER_RIDS <<< "$BEAGLE_SERVER_RIDS"; fi

# The WSL/SSH payloads ship as machine code too (Precompile.targets): a host's first connect does not wait for the server
# to be compiled, for an upload about 15 MB larger. BEAGLE_PRECOMPILE_PAYLOAD=off builds them without it.
PAYLOAD_PRECOMPILE="${BEAGLE_PRECOMPILE_PAYLOAD:-on}"
case "$PAYLOAD_PRECOMPILE" in
    on) PAYLOAD_PRECOMPILE_ARG="-p:BeaglePrecompile=true" ;;
    off) PAYLOAD_PRECOMPILE_ARG="-p:BeaglePrecompile=false" ;;
    *) echo "ERROR: BEAGLE_PRECOMPILE_PAYLOAD is 'on' or 'off', not '$PAYLOAD_PRECOMPILE'." >&2; exit 2 ;;
esac

# Builds the bctl command-line tool (tools/bctl, Go) for a .NET RID into $2. Static
# (CGO off), so the Linux build runs on any host the payload is deployed to. The daemon puts its
# own directory on the PATH of the terminals it spawns (PtyEnvironment), so the tool needs no
# install step wherever it sits beside the server or the app. BEAGLE_VERSION stamps `bctl version`.
# $3, when given, is the package to build instead of bctl itself (./cmd/beaglectl: the shim).
build_bctl() {
    local rid="$1" out="$2" pkg="${3:-.}" goos goarch
    case "$rid" in
        linux-x64)  goos=linux;   goarch=amd64 ;;
        win-x64)    goos=windows; goarch=amd64 ;;
        osx-x64)    goos=darwin;  goarch=amd64 ;;
        osx-arm64)  goos=darwin;  goarch=arm64 ;;
        *) echo "ERROR: no bctl target for RID $rid" >&2; exit 1 ;;
    esac
    local ldflags="-s -w"
    [ -n "${BEAGLE_VERSION:-}" ] && ldflags="$ldflags -X main.version=$BEAGLE_VERSION"
    step "Building bctl $pkg ($goos/$goarch) -> $out"
    (cd "$REPO_ROOT/tools/bctl" && CGO_ENABLED=0 GOOS="$goos" GOARCH="$goarch" go build -trimpath -ldflags "$ldflags" -o "$out" "$pkg")
}

# Builds bctl into the directory $2 for RID $1, with the beaglectl compatibility shim beside it
# (tools/bctl/cmd/beaglectl: runs the bctl next to it, for callers that still use the old name).
build_bctl_and_shim() {
    local rid="$1" dir="$2" exe=""
    case "$rid" in win-*) exe=".exe" ;; esac
    build_bctl "$rid" "$dir/bctl$exe"
    build_bctl "$rid" "$dir/beaglectl$exe" ./cmd/beaglectl
}

# Builds the agents' shim (tools/bctl/cmd/agentshim) for RID $1 into $2/agent-shim, as one copy per agent that takes
# BeagleTerm's tools only on its command line, each in a folder of its own: the daemon puts those first on a terminal's
# PATH (AgentPluginEnvironment.Shimmed, which names the same agents).
build_agent_shims() {
    local rid="$1" dir="$2" exe="" agent
    case "$rid" in win-*) exe=".exe" ;; esac
    rm -rf "$dir/agent-shim"
    build_bctl "$rid" "$dir/agent-shim/codex/codex$exe" ./cmd/agentshim
    for agent in copilot goose pi; do
        mkdir -p "$dir/agent-shim/$agent"
        cp -f "$dir/agent-shim/codex/codex$exe" "$dir/agent-shim/$agent/$agent$exe"
    done
}

# Copies bctl's agent plugin (tools/bctl/agent-plugin: a Claude Code marketplace holding
# the beagleterm plugin) into $1/agent-plugin. The daemon names $1/agent-plugin/beagleterm in every
# terminal's CLAUDE_CODE_PLUGIN_DIRS (AgentPluginEnvironment), so an agent started there finds the
# skills and the MCP server with no setup. bctl embeds the same files for `plugin install`.
copy_agent_plugin() {
    rm -rf "$1/agent-plugin"
    mkdir -p "$1/agent-plugin"
    cp -a "$REPO_ROOT/tools/bctl/agent-plugin/." "$1/agent-plugin/"
}

# The third-party notices (NOTICE) travel with every package and every payload: Porta.Pty, ConPTY and
# XTerm.NET are MIT-licensed on condition that their notice does.
copy_notice() {
    [ -f "$REPO_ROOT/NOTICE" ] || { echo "ERROR: NOTICE missing at the repository root - refusing to ship without it." >&2; exit 1; }
    cp -f "$REPO_ROOT/NOTICE" "$1/NOTICE"
}

if ! command -v go >/dev/null 2>&1; then
    echo "ERROR: go not found — bctl (tools/bctl) is part of every package, and shipping one without it fails verification." >&2
    exit 1
fi

# Content hash of a deployed payload, written to the .hash sidecar that stale-server
# detection compares against.
#
# This hashes the WHOLE payload. It used to hash BeagleTerm.SessionServer.dll alone — one file
# out of 109 in the FD layout and 296 in the SC one — so a release changing only Core.dll,
# Services.dll, Capabilities.dll, the embedded PsBash module or a dependency shipped an
# unchanged hash, and every remote host kept running the old server forever with nothing to
# show for it. The proof was in the artifacts: linux-x64.hash and linux-x64-fd.hash came out
# byte-identical across a 139MB and a 60MB payload.
#
# The manifest format is a CONTRACT shared with ServerVersionHash.ComputeDirectory in C#, which
# produces this same value when no sidecar exists. It is sha256sum's own output for every file,
# sorted by relative path under LC_ALL=C, hashed again. ServerVersionHashShellParityTests runs
# this function against the C# one so the two cannot drift apart unnoticed.
# *.pdb is excluded because deploy deletes pdbs on the remote.
# Delegates to the one implementation (ServerVersionHash.ComputeDirectory) rather than
# reimplementing it here.
#
# There were three producers of this number — this script, publish-windows.ps1, and the C#
# fallback — and all three hashed BeagleTerm.SessionServer.dll alone, one file out of a 296-file
# payload, so a release changing only Core/Services/Capabilities shipped an unchanged hash and
# every remote host kept running the old server. Fixing the shell one first proved the point the
# hard way: the PowerShell reimplementation silently disagreed with it on the very next run. A
# hash with more than one producer is a hash waiting to drift.
payload_hash() { server_tool --hash-dir "$1"; }

# Runs one of the session server's own build-time commands.
server_tool() {
    # On a Linux x64 machine the framework-dependent linux-x64 payload just published is that
    # implementation, so no second build of the server is needed to ask it.
    local fd_dll="$PUBLISH_DIR/session-server/linux-x64-fd/BeagleTerm.SessionServer.dll"
    if [ "$(uname -sm)" = "Linux x86_64" ] && [[ " ${SERVER_RIDS[*]} " == *" linux-x64 "* ]] && [ -f "$fd_dll" ]; then
        dotnet "$fd_dll" "$@"
        return
    fi
    local server_dll="$REPO_ROOT/src/BeagleTerm.SessionServer/bin/$CONFIGURATION/net10.0/BeagleTerm.SessionServer.dll"
    if [ ! -f "$server_dll" ]; then
        # The app publish no longer builds it as a side effect (-p:SkipSessionServer=true, below),
        # so build the tool itself: RID-less, into its own bin/<cfg>/net10.0/, which no
        # payload or app publish copies from.
        dotnet build "$REPO_ROOT/src/BeagleTerm.SessionServer/BeagleTerm.SessionServer.csproj" \
            -c "$CONFIGURATION" -p:SkipFrontend=true --nologo -v:q \
            ${VERSION_ARGS[@]+"${VERSION_ARGS[@]}"} ${FLEET_MSBUILD_ARGS[@]+"${FLEET_MSBUILD_ARGS[@]}"} >&2 || exit 1
    fi
    if [ ! -f "$server_dll" ]; then
        echo "ERROR: $server_dll not built — cannot run $1. (A wrong deploy hash would silently defeat redeploy-on-change.)" >&2
        exit 1
    fi
    dotnet "$server_dll" "$@"
}

# Writes payload_hash for $1 into $2. A payload with no server DLL is a broken build for the FD
# variant ($3 is the variant, $4 the FD variant name) — shipping it without a usable hash is how
# redeploy-on-change gets silently defeated.
write_payload_hash() {
    local dir="$1" out="$2" variant="$3" fd_variant="$4"
    if [ -f "$dir/BeagleTerm.SessionServer.dll" ]; then
        payload_hash "$dir" > "$out"
    elif [ "$variant" = "$fd_variant" ]; then
        echo "ERROR: $dir/BeagleTerm.SessionServer.dll missing — refusing to ship an FD session-server tarball with no hash." >&2
        exit 1
    fi
}

# BEAGLE_VERSION also stamps the .NET assemblies, as publish-windows.ps1's -Version does: the app,
# the local session server, the web host and both remote session-server payloads report it as their
# version (the payloads said 1.0.0 in v1.2.0-beta.1: `--version` and every remote daemon's health).
VERSION_ARGS=()
if [ -n "${BEAGLE_VERSION:-}" ]; then VERSION_ARGS=("-p:Version=$BEAGLE_VERSION"); fi
# A fleet runner's booking (FLEET_RUN_CORES, exported by fleet-run): -m:N holds every build and publish
# below to its MSBuild nodes (scripts/fleet-cores.ps1 does the same for the pwsh paths); each compiler's share
# is scripts/fleet-cores.props, which every build imports through Directory.Build.props. Nothing when unset.
FLEET_MSBUILD_ARGS=()
if [[ "${FLEET_RUN_CORES:-}" =~ ^[1-9][0-9]*$ ]]; then
    FLEET_MSBUILD_ARGS=("-m:$FLEET_RUN_CORES")
    # And every compiler's own fan-out: lowered to the booking, never raised (see fleet-cores.ps1).
    if ! [[ "${DOTNET_PROCESSOR_COUNT:-}" =~ ^[1-9][0-9]*$ ]] || [ "$DOTNET_PROCESSOR_COUNT" -gt "$FLEET_RUN_CORES" ]; then
        export DOTNET_PROCESSOR_COUNT=$FLEET_RUN_CORES
    fi
fi

# The date of the commit being built, stamped into every assembly (Directory.Build.props, BuildInfo.CommitDate)
# for the window's build chip. The commit's date, not the clock's, so a rebuild stays byte-identical and the
# payload hash redeploys no host; a variable, so the nested payload publishes inherit it.
if [ -z "${BEAGLE_COMMIT_DATE:-}" ]; then
    BEAGLE_COMMIT_DATE="$(git -C "$REPO_ROOT" log -1 --format=%cI 2>/dev/null || true)"
fi
export BEAGLE_COMMIT_DATE

# BEAGLE_SELF_CONTAINED=1 publishes the app, its local session server and the web host add-on with the
# .NET runtime (and, for beagle-web, ASP.NET Core) inside the package, so the machine needs no .NET at all.
# scripts/release-unix.sh sets it for the Linux and macOS archives. A Windows package always carries it, as from
# publish-windows.ps1. The remote-host payloads below are unaffected, they always ship both flavors.
APP_SC_ARGS=()
app_carries_runtime() { # <rid>: sets APP_SC_ARGS for the publishes of that RID
    APP_SC_ARGS=()
    case "$1" in win-*) ;; *) [ "${BEAGLE_SELF_CONTAINED:-}" = "1" ] || return 0 ;; esac
    APP_SC_ARGS=("-p:SelfContained=true")
    echo "Self-contained $1: the package carries the .NET runtime"
    # What an earlier build without it left: the SDK writes these files again only when a package changed, not when
    # SelfContained did, and would ship the old ones (verify-package: "mixed publish").
    local name tree dir
    for name in BeagleTerm BeagleTerm.SessionServer BeagleTerm.Web; do
        for tree in bin obj; do
            dir="$REPO_ROOT/src/$name/$tree/$CONFIGURATION/net10.0/$1"
            if [ -d "$dir" ]; then
                find "$dir" -maxdepth 1 -type f \( -name '*.deps.json' -o -name '*.runtimeconfig.json' -o -name '*.genruntimeconfig.cache' \) -delete
            fi
        done
    done
}

# The commit a Windows package names in `build-commit` (push-windows-commit.sh compares it with the installed one). Read
# before anything is built: a build writes into the checkout. Empty outside a git checkout: the package then names none.
BUILD_COMMIT="$(git -C "$REPO_ROOT" rev-parse --verify --quiet HEAD 2>/dev/null || true)"
if [ -n "$BUILD_COMMIT" ] && [ -n "$(git -C "$REPO_ROOT" status --porcelain)" ]; then BUILD_COMMIT="$BUILD_COMMIT changed"; fi

echo "Building BeagleTerm ($CONFIGURATION) for: ${RIDS[*]}"

# Independent steps run side by side (the frontend, each session-server flavour, the app). What shares an
# output tree never does: the app's publish of a RID and that RID's payload run one after the other.
LANE_LOGS="$(mktemp -d)"
trap 'rm -rf "$LANE_LOGS"' EXIT
LANE_PIDS=()
LANE_NAMES=()
lane_start() { # <name> <function> [args...]
    local name="$1"
    shift
    ( "$@" ) >"$LANE_LOGS/$name.log" 2>&1 &
    LANE_PIDS+=("$!")
    LANE_NAMES+=("$name")
}
lane_join() { # <name>: wait for it, print what it said, fail the build if it failed
    local i status=0
    for i in "${!LANE_NAMES[@]}"; do
        if [ "${LANE_NAMES[$i]}" = "$1" ]; then
            wait "${LANE_PIDS[$i]}" || status=$?
            LANE_NAMES[$i]=""  # joined once; a second RID asks again
            cat "$LANE_LOGS/$1.log"
            if [ "$status" != 0 ]; then echo "ERROR: the $1 step failed (exit $status)" >&2; exit 1; fi
            return 0
        fi
    done
}

# The files the session server beside the app runs first ship as machine code (Precompile.targets), so the first shell
# does not wait for them to be compiled. The app loads the same copies, so its publish gets the property too.
# BEAGLE_PRECOMPILE=off builds without it. The payloads have a switch of their own (above).
PRECOMPILE_ARG="-p:BeaglePrecompile=true"
VERIFY_ARGS=(-ExpectPrecompiled)
if [ "${BEAGLE_PRECOMPILE:-}" = off ]; then PRECOMPILE_ARG="-p:BeaglePrecompile=false"; VERIFY_ARGS=(); fi
VERIFY_ARGS+=(-PayloadPrecompiled "$PAYLOAD_PRECOMPILE")
RESTORE_ARG="$PRECOMPILE_ARG"
if [ "$PAYLOAD_PRECOMPILE" = on ]; then RESTORE_ARG="$PAYLOAD_PRECOMPILE_ARG"; fi

# Restore once for all RIDs, before anything runs side by side: every later step is --no-restore. The restore is what
# fetches the compiler that precompiling needs.
step "Restoring packages..."
dotnet restore "$PROJECT" "$PRECOMPILE_ARG"
dotnet restore "$SESSION_SERVER" "$RESTORE_ARG"
[ "${BEAGLE_NO_WEB:-}" = "1" ] || dotnet restore "$WEB_HOST"
case " ${RIDS[*]} " in *" win-"*) dotnet restore "$PTY_HOST" -p:SelfContained=true ;; esac

# Build frontend once upfront, then skip per-RID with SkipFrontend.
#
# Clear the outDir first. vite.config.ts sets emptyOutDir:false on purpose — concurrent
# MSBuild copy passes still enumerate the previous run's content-hashed filenames, and
# deleting those mid-copy is the MSB3030 race — so dev builds leave old bundles behind
# (dev-build.ps1 prunes anything over a week old after each build; 53 generations / 474 MB
# accumulated before anyone measured it). A publish is serial with no concurrent copy pass,
# so it is the one safe place to start from empty.
build_frontend() {
    local wwwroot="$REPO_ROOT/src/BeagleTerm/wwwroot" frontend="$REPO_ROOT/src/BeagleTerm.Frontend" key=""
    rm -rf "$wwwroot"
    if [ -n "${BEAGLE_BUILD_CACHE:-}" ]; then
        key="$(deploy_cache_key "$(node --version)" "$(env | grep '^VITE_' | LC_ALL=C sort)" -- "${DEPLOY_FRONTEND_INPUTS[@]}")"
        # The list of changes is git history, not an input of the bundle: it is written again from this checkout.
        if deploy_cache_restore frontend "$key" "$wwwroot" &&
            node -e 'import(process.argv[1]).then(m => require("fs").writeFileSync(process.argv[3], JSON.stringify(m.readChangelog(process.argv[2]))))' \
                "$frontend/src/changelog-build/changelog-gen.ts" "$frontend" "$wwwroot/changelog.json"; then
            step "Frontend unchanged: reused the bundle ${key:0:12}"
            return 0
        fi
        rm -rf "$wwwroot"
    fi
    step "Building frontend..."
    (cd "$frontend" && pnpm install --frozen-lockfile && pnpm run build)
    if [ -n "$key" ]; then deploy_cache_store frontend "$key" "$wwwroot"; fi
    step "Frontend built"
}

publish_local_server() { # <rid> <stage>
    step "Publishing local session server for $1"
    dotnet publish "$SESSION_SERVER" \
        -c "$CONFIGURATION" \
        -r "$1" \
        "$PRECOMPILE_ARG" \
        -p:SkipSessionServer=true \
        -p:SkipFrontend=true \
        -o "$2" \
        --no-restore \
        --nologo -v:q ${VERSION_ARGS[@]+"${VERSION_ARGS[@]}"} ${FLEET_MSBUILD_ARGS[@]+"${FLEET_MSBUILD_ARGS[@]}"} ${APP_SC_ARGS[@]+"${APP_SC_ARGS[@]}"}
}

publish_app() { # <rid>; publish_local_server has already filled "$LANE_LOGS/server-<rid>"
    local rid="$1" outdir
    outdir="$PUBLISH_DIR/$rid"
    step "Publishing $rid -> $outdir"
    # Clean first: `dotnet publish` does not clear its output directory, so a previous
    # build's files survive and get shipped. That is how six-month-old session servers
    # ended up inside a fresh package.
    rm -rf "$outdir"
    # SkipSessionServer: this script publishes every session-server payload itself (below). Without
    # it the app project's PublishSessionServer target runs a nested, UNVERSIONED `dotnet publish
    # -r linux-x64` of the session server, which rebuilds Core/Services/Capabilities into the very
    # bin/<cfg>/net10.0/linux-x64/ this linux-x64 publish copies from: the package shipped a 1.0.0.0
    # BeagleTerm.Core.dll under a deps.json naming 1.2.0.0, and its session server could not start
    # (v1.2.0-beta.1, caught by verify-package). Other RIDs build into other directories and never
    # showed it; a version-less dry run (0.0.0) cannot show it either.
    dotnet publish "$PROJECT" \
        -c "$CONFIGURATION" \
        -r "$rid" \
        -o "$outdir" \
        "$PRECOMPILE_ARG" \
        -p:SkipFrontend=true \
        -p:SkipSessionServer=true \
        --no-restore ${VERSION_ARGS[@]+"${VERSION_ARGS[@]}"} ${FLEET_MSBUILD_ARGS[@]+"${FLEET_MSBUILD_ARGS[@]}"} ${APP_SC_ARGS[@]+"${APP_SC_ARGS[@]}"}

    # LOCAL session server, alongside the app binary.
    #
    # LocalSessionBridge.FindServerBinary() probes AppContext.BaseDirectory for
    # BeagleTerm.SessionServer.{dll,exe}. Its other probe is a dev-tree path that does not
    # exist in an install, and the "fall back to in-process" branch does NOT produce a
    # working bridge — it surfaces "Local SessionServer bridge is not available" and every
    # local session fails. Until this was added, every published app (all RIDs) shipped
    # without a local daemon and could only open remote sessions.
    #
    # The embedded session-server/<rid>{,-fd} directories below are a different thing: those
    # are payloads pushed to WSL/SSH hosts, not the local daemon.
    local local_srv_stage="$LANE_LOGS/server-$rid"
    # Copy only what the app does not already carry. App and server are built from the same
    # source in the same run, so their shared Core/Services assemblies are identical, but
    # overwriting them risks the very assembly-resolution confusion the dev-tree probe exists
    # to avoid. The server's own files always win.
    (
        cd "$local_srv_stage"
        find . -type f ! -name '*.pdb' -print0 | while IFS= read -r -d '' f; do
            rel="${f#./}"
            case "$rel" in
                BeagleTerm.SessionServer.*) cp -f "$f" "$outdir/$rel" ;;
                *) [ -e "$outdir/$rel" ] || { mkdir -p "$outdir/$(dirname "$rel")"; cp -f "$f" "$outdir/$rel"; } ;;
            esac
        done
    )
    rm -rf "$local_srv_stage"

    # The PTY host, with a runtime of its own: on Windows it runs from a copy outside the package and outlives the next
    # install (PtyHostRouting.Install). Its own bin/obj, as the FD payload has: the server's publish has just built the
    # host without a runtime, and the SDK would ship that build's deps.json.
    case "$rid" in win-*)
        step "Publishing the PTY host for $rid"
        dotnet publish "$PTY_HOST" -c "$CONFIGURATION" -r "$rid" \
            -p:OutputPath="bin/$CONFIGURATION-sc/$rid/" \
            -p:IntermediateOutputPath="obj/$CONFIGURATION-sc/$rid/" \
            -p:DebugType=none \
            -o "$outdir/ptyhost" \
            --no-restore \
            --nologo -v:q ${VERSION_ARGS[@]+"${VERSION_ARGS[@]}"} ${FLEET_MSBUILD_ARGS[@]+"${FLEET_MSBUILD_ARGS[@]}"} "${APP_SC_ARGS[@]}"
    ;; esac

    # The web host add-on, beside the app: an executable of its own because it alone needs the ASP.NET
    # Core runtime, so the app launches without it. Same copy rule as the local server: its own files
    # always, shared ones only if absent. Never its BeagleTerm.* copies — the app's must stay the app's
    # (BeagleTerm.runtimeconfig.json in particular names no ASP.NET Core; verify-package checks).
    if [ "${BEAGLE_NO_WEB:-}" != "1" ]; then
        step "Publishing web host add-on (beagle-web) for $rid"
        web_stage="$(mktemp -d)"
        dotnet publish "$WEB_HOST" \
            -c "$CONFIGURATION" \
            -r "$rid" \
            -p:SkipSessionServer=true \
            -p:SkipFrontend=true \
            -o "$web_stage" \
            --no-restore \
            --nologo -v:q ${VERSION_ARGS[@]+"${VERSION_ARGS[@]}"} ${FLEET_MSBUILD_ARGS[@]+"${FLEET_MSBUILD_ARGS[@]}"} ${APP_SC_ARGS[@]+"${APP_SC_ARGS[@]}"}
        (
            cd "$web_stage"
            find . -type f ! -name '*.pdb' -print0 | while IFS= read -r -d '' f; do
                rel="${f#./}"
                case "$rel" in
                    beagle-web|beagle-web.*) cp -f "$f" "$outdir/$rel" ;;
                    *) [ -e "$outdir/$rel" ] || { mkdir -p "$outdir/$(dirname "$rel")"; cp -f "$f" "$outdir/$rel"; } ;;
                esac
            done
        )
        rm -rf "$web_stage"
    fi

    # The command-line tool, beside the app (where the local daemon runs from), and its old name's shim.
    build_bctl_and_shim "$rid" "$outdir"
    build_agent_shims "$rid" "$outdir"
    # ...and its tmux shim: the same binary named tmux, which the daemon puts FIRST on a
    # terminal's PATH (FakeTmuxEnvironment). A copy, not a symlink.
    mkdir -p "$outdir/tmux-shim"
    case "$rid" in
        win-*) cp -f "$outdir/bctl.exe" "$outdir/tmux-shim/tmux.exe" ;;
        *)     cp -f "$outdir/bctl" "$outdir/tmux-shim/tmux" ;;
    esac
    # ...and program-ask, the Program Question Protocol's helper (PROGRAM_QUESTION_ASK): the same binary again.
    case "$rid" in
        win-*) cp -f "$outdir/bctl.exe" "$outdir/program-ask.exe" ;;
        *)     cp -f "$outdir/bctl" "$outdir/program-ask" ;;
    esac
    copy_agent_plugin "$outdir"
    copy_notice "$outdir"
    case "$rid" in win-*) if [ -n "$BUILD_COMMIT" ]; then printf '%s\n' "$BUILD_COMMIT" > "$outdir/build-commit"; fi ;; esac
    # The menu icon scripts/install.sh gives the .desktop entry (Linux) and the launcher bundle (macOS).
    case "$rid" in win-*) ;; *) cp -f "$REPO_ROOT/assets/icon/beagle-term-256.png" "$outdir/beagle-term.png" ;; esac
}

# The session servers that run inside WSL and SSH hosts, two variants per RID:
#   {rid}     — self-contained (bundles .NET runtime; works everywhere)
#   {rid}-fd  — framework-dependent (smaller; requires .NET >= 10 on the remote host)
# The app picks {rid}-fd when dotnet >= 10 is detected on the remote, falling back to {rid}. They are
# published side by side, each into an output tree of its own (below).
publish_payload_sc() { # <server_rid>
    local server_rid="$1" server_outdir="$PUBLISH_DIR/session-server/$1"
    step "Publishing session-server (self-contained) $server_rid -> $server_outdir"
    dotnet publish "$SESSION_SERVER" \
        -c "$CONFIGURATION" \
        -r "$server_rid" \
        -p:SelfContained=true \
        -o "$server_outdir" \
        --no-restore ${PAYLOAD_ARGS[@]+"${PAYLOAD_ARGS[@]}"} ${VERSION_ARGS[@]+"${VERSION_ARGS[@]}"} ${FLEET_MSBUILD_ARGS[@]+"${FLEET_MSBUILD_ARGS[@]}"}
}
publish_payload_fd() { # <server_rid>
    local server_rid="$1" server_fd_outdir
    server_fd_outdir="$PUBLISH_DIR/session-server/$server_rid-fd"
    step "Publishing session-server (framework-dependent) $server_rid -> $server_fd_outdir"
    dotnet publish "$SESSION_SERVER" \
        -c "$CONFIGURATION" \
        -r "$server_rid" \
        -p:SelfContained=false \
        -p:OutputPath="bin/$CONFIGURATION/net10.0/$server_rid-fd/" \
        -p:IntermediateOutputPath="obj/$CONFIGURATION/net10.0/$server_rid-fd/" \
        -o "$server_fd_outdir" \
        --no-restore ${PAYLOAD_ARGS[@]+"${PAYLOAD_ARGS[@]}"} ${VERSION_ARGS[@]+"${VERSION_ARGS[@]}"} ${FLEET_MSBUILD_ARGS[@]+"${FLEET_MSBUILD_ARGS[@]}"}
}

build_payloads() { # <server_rid>
    local server_rid="$1" key="" commit="" date="" item
    local top="$PUBLISH_DIR/session-server"
    local server_outdir="$top/$server_rid" server_fd_outdir="$top/$server_rid-fd"
    local items=("$server_rid" "$server_rid-fd" "$server_rid".{tar.gz,hash,list} "$server_rid-fd".{tar.gz,hash,list})
    PAYLOAD_ARGS=("$PAYLOAD_PRECOMPILE_ARG")
    # `dotnet publish` never cleans its -o directory. These top-level dirs persist between
    # runs and are what the app packages are made from, so a dependency removed
    # from the project would keep shipping from the last publish. Remove them, and their
    # tar/hash/list artifacts, first.
    rm -rf "$server_outdir" "$server_fd_outdir" "$server_outdir".{tar.gz,hash,list} "$server_fd_outdir".{tar.gz,hash,list}
    mkdir -p "$top"
    if [ -n "${BEAGLE_BUILD_CACHE:-}" ]; then
        # A payload is stamped with the last commit that changed what goes into it, not with HEAD, so it is a
        # function of its inputs: unchanged inputs give the same bytes and the same hash, and no host is asked
        # to replace its server for a change to the window alone.
        commit="$(git -C "$REPO_ROOT" log -1 --format=%H -- "${DEPLOY_PAYLOAD_INPUTS[@]}")"
        date="$(git -C "$REPO_ROOT" log -1 --format=%cI -- "${DEPLOY_PAYLOAD_INPUTS[@]}")"
        export BEAGLE_COMMIT_DATE="$date"
        PAYLOAD_ARGS+=("-p:SourceRevisionId=$commit")
        key="$(deploy_cache_key "$server_rid" "$CONFIGURATION" "precompile=$PAYLOAD_PRECOMPILE" "${BEAGLE_VERSION:-}" "$commit" "$date" "$(dotnet --version)" "$(go version)" -- "${DEPLOY_PAYLOAD_INPUTS[@]}")"
        if deploy_cache_restore "payload-$server_rid" "$key" "$LANE_LOGS/payload-$server_rid"; then
            for item in "${items[@]}"; do mv "$LANE_LOGS/payload-$server_rid/$item" "$top/$item"; done
            step "Session server unchanged: reused the payloads ${key:0:12}"
            return 0
        fi
    fi
    # Two publishes beside the app's and the frontend: each gets a quarter of the booking, so together they do
    # not starve the frontend bundle (one thread, and usually the longest step) or double the run's memory.
    if [[ "${FLEET_RUN_CORES:-}" =~ ^[1-9][0-9]*$ ]] && [ "$FLEET_RUN_CORES" -ge 4 ]; then
        FLEET_MSBUILD_ARGS=("-m:$((FLEET_RUN_CORES / 4))")
        export DOTNET_PROCESSOR_COUNT=$((FLEET_RUN_CORES / 4))
    fi
    publish_payload_sc "$server_rid" & local sc_pid=$!
    publish_payload_fd "$server_rid" & local fd_pid=$!
    wait "$sc_pid"
    wait "$fd_pid"
    # Native SQLite asset guard: the db capability is dead without the platform's native
    # e_sqlite3 sitting next to the managed provider. A stripped/absent asset must fail the
    # build here — never ship a session-server package whose db.connect degrades to
    # CapabilityUnavailable on the remote host. Mirrors the FD-hash guard below.
    case "$server_rid" in
        linux-*) native_lib="libe_sqlite3.so"; pty_lib="libporta_pty.so" ;;
        osx-*)   native_lib="libe_sqlite3.dylib"; pty_lib="libporta_pty.dylib" ;;
        *)       native_lib=""; pty_lib="" ;;
    esac
    # Porta.Pty's native shim: no PTY can be spawned on the host without it.
    if [ -n "$pty_lib" ]; then
        for variant_dir in "$server_outdir" "$server_fd_outdir"; do
            if [ ! -f "$variant_dir/$pty_lib" ]; then
                echo "ERROR: $variant_dir/$pty_lib missing - refusing to ship a session-server package that cannot spawn a terminal." >&2
                exit 1
            fi
        done
    fi
    if [ -n "$native_lib" ]; then
        for variant_dir in "$server_outdir" "$server_fd_outdir"; do
            if [ ! -f "$variant_dir/$native_lib" ]; then
                echo "ERROR: $variant_dir/$native_lib missing — refusing to ship a session-server package without its native SQLite asset." >&2
                exit 1
            fi
        done
        # The FD flavor must not carry the SC flavor's deps.json (runtime pack entries make the
        # host look for libcoreclr beside the app and fail with "Could not resolve CoreCLR path").
        # It happens whenever both flavors share bin/obj, which is why the FD publish above pins
        # its own OutputPath/IntermediateOutputPath.
        if grep -q runtimepack "$server_fd_outdir/BeagleTerm.SessionServer.deps.json"; then
            echo "ERROR: $server_fd_outdir/BeagleTerm.SessionServer.deps.json lists runtime pack assets — the framework-dependent payload was built from the self-contained output." >&2
            exit 1
        fi
        for variant_dir in "$server_outdir" "$server_fd_outdir"; do
            if [ ! -f "$variant_dir/Microsoft.Data.Sqlite.dll" ]; then
                echo "ERROR: $variant_dir/Microsoft.Data.Sqlite.dll missing — managed SQLite provider not packaged." >&2
                exit 1
            fi
        done
    fi

    # bctl (and the beaglectl shim) ride in both payload variants, BEFORE they are embedded and
    # hashed (the hash covers every file), so a terminal on the host finds it.
    build_bctl_and_shim "$server_rid" "$server_outdir"
    cp -f "$server_outdir/bctl" "$server_fd_outdir/bctl"
    cp -f "$server_outdir/beaglectl" "$server_fd_outdir/beaglectl"
    build_agent_shims "$server_rid" "$server_outdir"
    rm -rf "$server_fd_outdir/agent-shim"
    cp -R "$server_outdir/agent-shim" "$server_fd_outdir/agent-shim"
    # The tmux shim (FakeTmuxEnvironment): the same binary as tmux-shim/tmux, a copy.
    for shim_dir in "$server_outdir" "$server_fd_outdir"; do
        mkdir -p "$shim_dir/tmux-shim"
        cp -f "$server_outdir/bctl" "$shim_dir/tmux-shim/tmux"
        cp -f "$server_outdir/bctl" "$shim_dir/program-ask"
        copy_agent_plugin "$shim_dir"
        copy_notice "$shim_dir"
    done

    # Pre-built tar.gz + hash for each variant, so WSL/SSH bootstrap does not tar at runtime, and the list of the
    # archive's files, which stands in for the folder in the package.
    for variant in "$server_rid" "$server_rid-fd"; do
        step "Creating $variant.tar.gz + .hash + .list"
        tar -C "$top/$variant" -cf - . | $GZIP_CMD >"$top/$variant.tar.gz"
        write_payload_hash "$top/$variant" "$top/$variant.hash" "$variant" "$server_rid-fd"
        server_tool --list-dir "$top/$variant" >"$top/$variant.list"
    done
    if [ -n "$key" ]; then
        local store="$LANE_LOGS/store-$server_rid"
        mkdir -p "$store"
        for item in "${items[@]}"; do cp -a "$top/$item" "$store/$item"; done
        deploy_cache_store "payload-$server_rid" "$key" "$store"
        rm -rf "$store"
    fi
}

GZIP_CMD="gzip"
if command -v pigz >/dev/null 2>&1; then GZIP_CMD="pigz"; fi

# The frontend and every payload whose RID the app is not also published for start now.
lane_start frontend build_frontend
# BEAGLE_BUILD_FRONTEND_FIRST=1 lets it end before .NET starts. Beside each other they peaked at 6.5 GB (2.4 the frontend,
# 3.6 .NET), which a shared machine rarely has free: such a build waited longer for that memory than it saved.
if [ "${BEAGLE_BUILD_FRONTEND_FIRST:-}" = 1 ]; then lane_join frontend; fi
for server_rid in "${SERVER_RIDS[@]}"; do
    case " ${RIDS[*]} " in
        *" $server_rid "*) ;;
        *) lane_start "payload-$server_rid" build_payloads "$server_rid" ;;
    esac
done
for rid in "${RIDS[@]}"; do
    app_carries_runtime "$rid"
    publish_local_server "$rid" "$LANE_LOGS/server-$rid"
    lane_join frontend
    publish_app "$rid"
done
for server_rid in "${SERVER_RIDS[@]}"; do
    case " ${RIDS[*]} " in
        *" $server_rid "*) build_payloads "$server_rid" ;;
        *) lane_join "payload-$server_rid" ;;
    esac
done

# Embed both variants in each main app publish dir, packed (tar.gz, .hash, .list) and not as folders too: each platform's app carries
# every Unix server, so that cross-platform auto-deploy works (e.g. a Windows app deploying to WSL).
for server_rid in "${SERVER_RIDS[@]}"; do
    for rid in "${RIDS[@]}"; do
        app_outdir="$PUBLISH_DIR/$rid"
        if [ -d "$app_outdir" ]; then
            mkdir -p "$app_outdir/session-server"
            for variant in "$server_rid" "$server_rid-fd"; do
                cp -a "$PUBLISH_DIR/session-server/$variant".{tar.gz,hash,list} "$app_outdir/session-server/"
            done
        fi
    done
done

# ps-bash's module as files of the Windows package, signed with it. Without them every session unpacks it to %TEMP%,
# which a company's AppLocker or App Control rules commonly block (docs/design/windows-local-persistence.md 7.1).
for rid in "${RIDS[@]}"; do
    case "$rid" in win-*) server_tool --write-psbash "$PUBLISH_DIR/$rid" ;; esac
done

# ---- package verification -------------------------------------------------------
# The failures worth guarding are the SILENT ones: a package that builds, installs, and
# launches a window, then fails at the first user action. Each check corresponds to a way
# that has actually happened.
#
# The ONE implementation is scripts/verify-package.ps1; this delegates to it once per RID.
# It used to be duplicated inline here ("keep them in step") and the two lists drifted.
# pwsh is a build prerequisite — it is present wherever this script is run (WSL dev distro,
# macOS with homebrew pwsh). Fail fast if it is not, rather than skipping verification.
if ! command -v pwsh >/dev/null 2>&1; then
    echo "ERROR: pwsh not found — package verification (scripts/verify-package.ps1) cannot run." >&2
    exit 1
fi
echo ""
step "Verifying packages"
verify_failed=0
for rid in "${RIDS[@]}"; do
    outdir="$PUBLISH_DIR/$rid"
    rid_verify_args=()
    case "$rid" in win-*) rid_verify_args=(-ExpectSelfContained) ;; esac
    if pwsh -NoProfile -File "$REPO_ROOT/scripts/verify-package.ps1" -Path "$outdir" -Rid "$rid" ${rid_verify_args[@]+"${rid_verify_args[@]}"} ${VERIFY_ARGS[@]+"${VERIFY_ARGS[@]}"}; then
        echo "  $rid: ok"
    else
        verify_failed=1
    fi
done

if [ "$verify_failed" -ne 0 ]; then
    echo "" >&2
    echo "Package verification FAILED — refusing to ship a broken build." >&2
    exit 1
fi

echo ""
step "Build complete. Artifacts:"
for rid in "${RIDS[@]}"; do
    outdir="$PUBLISH_DIR/$rid"
    if [ -d "$outdir" ]; then
        size=$(du -sh "$outdir" | cut -f1)
        echo "  $rid: $outdir ($size)"
    else
        echo "  $rid: MISSING"
    fi
done
for server_rid in "${SERVER_RIDS[@]}"; do
    outdir="$PUBLISH_DIR/session-server/$server_rid"
    if [ -d "$outdir" ]; then
        size=$(du -sh "$outdir" | cut -f1)
        echo "  session-server/$server_rid: $outdir ($size)"
    else
        echo "  session-server/$server_rid: MISSING"
    fi
    fd_outdir="$PUBLISH_DIR/session-server/$server_rid-fd"
    if [ -d "$fd_outdir" ]; then
        size=$(du -sh "$fd_outdir" | cut -f1)
        echo "  session-server/$server_rid-fd: $fd_outdir ($size)"
    else
        echo "  session-server/$server_rid-fd: MISSING"
    fi
done
