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

# Restore cannot be run in locked mode here, and it is worth saying why so nobody "fixes" it:
#   * with no -r, the referenced projects have an empty runtime graph while their lockfiles
#     carry linux-x64 -> NU1004 (the same failure verify-current-source-security.ps1 hits);
#   * with -r linux-x64, BeagleTerm.SessionServer's own lockfile lists
#     linux-x64;osx-arm64;osx-x64 -> NU1004 again, from the other direction.
# No single RID satisfies both, so the restore runs unlocked — and an unlocked restore will
# quietly RESOLVE NEWER PACKAGES (a first run here bumped four lockfiles, 7.5.9 -> 7.5.10 among
# them). AGENTS.md § "Never commit packages.lock.json RID churn" tells humans to git-checkout
# the lockfiles afterwards; doing it here means the footgun cannot fire at all.
LOCKFILES=(
    "$REPO_ROOT/src/BeagleTerm.Capabilities/packages.lock.json"
    "$REPO_ROOT/src/BeagleTerm.Core/packages.lock.json"
    "$REPO_ROOT/src/BeagleTerm.Services/packages.lock.json"
    "$REPO_ROOT/src/BeagleTerm.SessionServer/packages.lock.json"
)

restore_lockfiles() {
    local changed=0
    for f in "${LOCKFILES[@]}"; do
        if ! git -C "$REPO_ROOT" diff --quiet -- "$f" 2>/dev/null; then
            changed=1
            git -C "$REPO_ROOT" checkout -- "$f"
        fi
    done
    [ "$changed" = 1 ] && echo "==> Reverted packages.lock.json churn from the unlocked restore."
    return 0
}
trap restore_lockfiles EXIT

echo "==> Restoring $RID"
dotnet restore "$SESSION_SERVER" -r "$RID" --nologo -v:q

publish_variant() {
    local self_contained="$1" outdir="$2"
    echo "==> Publishing session-server (SelfContained=$self_contained) -> $outdir"
    # dotnet publish does not clear its output, so a previous build's files survive and ship.
    rm -rf "$outdir"
    dotnet publish "$SESSION_SERVER" \
        -c "$CONFIGURATION" \
        -r "$RID" \
        -p:SelfContained="$self_contained" \
        -o "$outdir" \
        --no-restore --nologo -v:q

    # Same guard scripts/build.sh applies: the db capability is dead without the native
    # provider beside the managed one, and it fails at db.connect on the remote rather than
    # here. Refuse to ship the payload instead.
    for required in libe_sqlite3.so Microsoft.Data.Sqlite.dll BeagleTerm.SessionServer.dll; do
        if [ ! -f "$outdir/$required" ]; then
            echo "ERROR: $outdir/$required missing — refusing to publish an incomplete payload." >&2
            exit 1
        fi
    done
}

publish_variant true  "$REPO_ROOT/publish/session-server/$RID"
publish_variant false "$REPO_ROOT/publish/session-server/$RID-fd"

echo "==> Done. Refresh the fixtures with: tman fixtures"
