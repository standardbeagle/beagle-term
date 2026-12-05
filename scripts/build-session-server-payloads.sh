#!/usr/bin/env bash
#
# Publishes ONLY the linux session-server payloads that WSL/SSH hosts (and the E2E fixtures)
# deploy — the two variants the app chooses between:
#
#   publish/session-server/linux-x64      self-contained (bundles .NET; works anywhere)
#   publish/session-server/linux-x64-fd   framework-dependent (needs .NET >= 10 on the host)
#
# scripts/build.sh does this too, but builds the frontend first, and that step needs a
# WSL-native pnpm. When corepack inside WSL resolves to a Windows nvm install it dies with
# ERR_VM_DYNAMIC_IMPORT_CALLBACK_MISSING before reaching any dotnet work — which left the SSH
# fixture pinned to a stale payload and the whole remote E2E tier testing code nobody wrote.
# The payloads have no frontend in them, so this path skips it entirely.
#
# Usage (from WSL, or `wsl.exe -d <distro> -- bash scripts/build-session-server-payloads.sh`):
#   bash scripts/build-session-server-payloads.sh [Configuration]
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
SESSION_SERVER="$REPO_ROOT/src/BeagleTerm.SessionServer/BeagleTerm.SessionServer.csproj"
CONFIGURATION="${1:-Release}"
RID=linux-x64

# A PLAIN restore, on purpose (AGENTS.md security requirement 5). Every project the session
# server references declares `<RuntimeIdentifiers>win-x64;linux-x64;osx-x64;osx-arm64</RuntimeIdentifiers>`,
# so a plain restore writes every net10.0/<rid> lockfile section for every project.
# `-r linux-x64` narrows the restore to one RID and STRIPS the other two from the lockfiles —
# the same damage the old "git checkout the lockfiles afterwards" trap used to paper over, and
# which that trap would also have hidden if a RuntimeIdentifiers line went missing. If this
# restore ever diffs a lockfile, that is the signal: a RID declaration has gone missing, and the
# fix is in the csproj, not here.
echo "==> Restoring"
dotnet restore "$SESSION_SERVER" --nologo -v:q

publish_variant() {
    local self_contained="$1" outdir="$2"
    # The FD flavor gets its own bin/obj: sharing them with the SC flavor makes the incremental
    # deps.json generator hand the second publish the first flavor's file, and an FD payload with
    # runtime pack entries fails on the host with "Could not resolve CoreCLR path".
    local flavor_props=()
    if [ "$self_contained" = false ]; then
        flavor_props=(-p:OutputPath="bin/$CONFIGURATION/net10.0/$RID-fd/" -p:IntermediateOutputPath="obj/$CONFIGURATION/net10.0/$RID-fd/")
    fi
    echo "==> Publishing session-server (SelfContained=$self_contained) -> $outdir"
    # dotnet publish does not clear its output, so a previous build's files survive and ship.
    rm -rf "$outdir"
    dotnet publish "$SESSION_SERVER" \
        -c "$CONFIGURATION" \
        -r "$RID" \
        -p:SelfContained="$self_contained" \
        "${flavor_props[@]}" \
        -o "$outdir" \
        --no-restore --nologo -v:q

    # Same guard scripts/build.sh applies: the db capability is dead without the native
    # provider beside the managed one, and it fails at db.connect on the remote rather than
    # here. Refuse to ship the payload instead.
    # The third-party notices ride in every payload (Porta.Pty, ConPTY, XTerm.NET are MIT on that condition).
    [ -f "$REPO_ROOT/NOTICE" ] || { echo "ERROR: NOTICE missing at the repository root - refusing to publish without it." >&2; exit 1; }
    cp -f "$REPO_ROOT/NOTICE" "$outdir/NOTICE"

    # libporta_pty.so is Porta.Pty's native shim: without it every PTY spawn on the host fails.
    for required in libe_sqlite3.so libporta_pty.so Microsoft.Data.Sqlite.dll BeagleTerm.SessionServer.dll NOTICE; do
        if [ ! -f "$outdir/$required" ]; then
            echo "ERROR: $outdir/$required missing — refusing to publish an incomplete payload." >&2
            exit 1
        fi
    done
    if [ "$self_contained" = false ] && grep -q runtimepack "$outdir/BeagleTerm.SessionServer.deps.json"; then
        echo "ERROR: $outdir/BeagleTerm.SessionServer.deps.json lists runtime pack assets — the framework-dependent payload was built from the self-contained output." >&2
        exit 1
    fi
}

publish_variant true  "$REPO_ROOT/publish/session-server/$RID"
publish_variant false "$REPO_ROOT/publish/session-server/$RID-fd"

echo "==> Done. Refresh the fixtures with: tman fixtures"
