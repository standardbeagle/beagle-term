#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
PROJECT="$REPO_ROOT/src/BeagleTerm/BeagleTerm.csproj"
SESSION_SERVER="$REPO_ROOT/src/BeagleTerm.SessionServer/BeagleTerm.SessionServer.csproj"
PUBLISH_DIR="$REPO_ROOT/publish"
CONFIGURATION="${1:-Release}"

RIDS=(linux-x64 win-x64 osx-x64 osx-arm64)
# Session server only targets Unix platforms (runs inside WSL/SSH remotes)
SERVER_RIDS=(linux-x64 osx-x64 osx-arm64)

echo "Building BeagleTerm ($CONFIGURATION) for: ${RIDS[*]}"

# Build frontend once upfront, then skip per-RID with SkipFrontend
echo "==> Building frontend..."
(cd "$REPO_ROOT/src/BeagleTerm.Frontend" && pnpm install --frozen-lockfile && pnpm run build)

# Restore once for all RIDs
echo "==> Restoring packages..."
dotnet restore "$PROJECT"
dotnet restore "$SESSION_SERVER"

for rid in "${RIDS[@]}"; do
    outdir="$PUBLISH_DIR/$rid"
    echo "==> Publishing $rid -> $outdir"
    dotnet publish "$PROJECT" \
        -c "$CONFIGURATION" \
        -r "$rid" \
        -o "$outdir" \
        -p:SkipFrontend=true \
        --no-restore
done

# Publish session server for each supported RID and embed in main publish dirs.
# Each platform's deploy includes server binaries for all Unix targets so that
# cross-platform auto-deploy works (e.g., Windows app deploying to WSL).
#
# Two variants are published per RID:
#   {rid}     — self-contained (bundles .NET runtime; works everywhere)
#   {rid}-fd  — framework-dependent (smaller; requires .NET >= 10 on the remote host)
# The app picks {rid}-fd when dotnet >= 10 is detected on the remote, falling back to {rid}.
for server_rid in "${SERVER_RIDS[@]}"; do
    server_outdir="$PUBLISH_DIR/session-server/$server_rid"
    echo "==> Publishing session-server (self-contained) $server_rid -> $server_outdir"
    dotnet publish "$SESSION_SERVER" \
        -c "$CONFIGURATION" \
        -r "$server_rid" \
        -p:SelfContained=true \
        -o "$server_outdir" \
        --no-restore

    server_fd_outdir="$PUBLISH_DIR/session-server/$server_rid-fd"
    echo "==> Publishing session-server (framework-dependent) $server_rid -> $server_fd_outdir"
    dotnet publish "$SESSION_SERVER" \
        -c "$CONFIGURATION" \
        -r "$server_rid" \
        -p:SelfContained=false \
        -o "$server_fd_outdir" \
        --no-restore

    # Native SQLite asset guard: the db capability is dead without the platform's native
    # e_sqlite3 sitting next to the managed provider. A stripped/absent asset must fail the
    # build here — never ship a session-server package whose db.connect degrades to
    # CapabilityUnavailable on the remote host. Mirrors the FD-hash guard below.
    case "$server_rid" in
        linux-*) native_lib="libe_sqlite3.so" ;;
        osx-*)   native_lib="libe_sqlite3.dylib" ;;
        *)       native_lib="" ;;
    esac
    if [ -n "$native_lib" ]; then
        for variant_dir in "$server_outdir" "$server_fd_outdir"; do
            if [ ! -f "$variant_dir/$native_lib" ]; then
                echo "ERROR: $variant_dir/$native_lib missing — refusing to ship a session-server package without its native SQLite asset." >&2
                exit 1
            fi
            if [ ! -f "$variant_dir/Microsoft.Data.Sqlite.dll" ]; then
                echo "ERROR: $variant_dir/Microsoft.Data.Sqlite.dll missing — managed SQLite provider not packaged." >&2
                exit 1
            fi
        done
    fi

    # Embed both variants in each main app publish dir
    for rid in "${RIDS[@]}"; do
        app_outdir="$PUBLISH_DIR/$rid"
        if [ -d "$app_outdir" ]; then
            embed_dir="$app_outdir/session-server/$server_rid"
            mkdir -p "$embed_dir"
            cp -a "$server_outdir"/. "$embed_dir"/

            embed_fd_dir="$app_outdir/session-server/$server_rid-fd"
            mkdir -p "$embed_fd_dir"
            cp -a "$server_fd_outdir"/. "$embed_fd_dir"/
        fi
    done

    # Create pre-built tar.gz + hash for each variant (top-level and embedded).
    # This avoids runtime tar creation during WSL/SSH bootstrap.
    for variant in "$server_rid" "$server_rid-fd"; do
        # Top-level publish dir
        top_path="$PUBLISH_DIR/session-server/$variant"
        if [ -d "$top_path" ]; then
            echo "  Creating $variant.tar.gz + .hash (top-level)"
            tar czf "$top_path.tar.gz" -C "$top_path" .
            dll="$top_path/BeagleTerm.SessionServer.dll"
            if [ -f "$dll" ]; then
                sha256sum "$dll" | cut -d' ' -f1 > "$top_path.hash"
            elif [ "$variant" = "$server_rid-fd" ]; then
                # The FD tarball is what stale-binary detection hashes; shipping it without a
                # .hash silently defeats redeploy-on-change. A missing DLL is a build failure.
                echo "ERROR: $dll missing — refusing to ship an FD session-server tarball with no hash." >&2
                exit 1
            fi
        fi

        # Embedded in each app dir
        for rid in "${RIDS[@]}"; do
            embed_path="$PUBLISH_DIR/$rid/session-server/$variant"
            if [ -d "$embed_path" ]; then
                echo "  Creating $variant.tar.gz + .hash ($rid)"
                tar czf "$embed_path.tar.gz" -C "$embed_path" .
                dll="$embed_path/BeagleTerm.SessionServer.dll"
                if [ -f "$dll" ]; then
                    sha256sum "$dll" | cut -d' ' -f1 > "$embed_path.hash"
                elif [ "$variant" = "$server_rid-fd" ]; then
                    echo "ERROR: $dll missing — refusing to ship an FD session-server tarball with no hash." >&2
                    exit 1
                fi
            fi
        done
    done
done

echo ""
echo "Build complete. Artifacts:"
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
