#!/usr/bin/env bash
# Build one Linux or macOS release archive into releases/.
#
#   scripts/release-unix.sh <version> <rid>      # rid: linux-x64 | osx-x64 | osx-arm64
#
# Produces releases/BeagleTerm-<rid>.tar.gz: the app directory scripts/build.sh publishes for <rid>
# (app, local session server beside it, the linux-x64 host payloads, bctl and its beaglectl shim, the agent plugin),
# under a top-level BeagleTerm/ directory. build.sh has already run scripts/verify-package.ps1 on it
# before this packs it, and refuses to finish if that fails.
#
# The asset names carry no version so `releases/latest/download/BeagleTerm-<rid>.tar.gz` is a
# stable link; the version is inside the app and on the release.
#
# The app is self-contained: the archive carries the .NET runtime (and ASP.NET Core for the optional
# beagle-web add-on), so the machine needs no .NET at all, and LocalSessionBridge starts the local daemon
# through its apphost rather than `dotnet exec`. BEAGLE_SELF_CONTAINED=0 builds the framework-dependent
# archive instead (needs the .NET 10 runtime with `dotnet` on PATH), for comparison. Windows stays
# framework-dependent (Velopack). There is no self-update on Linux or macOS yet; a new version is a new
# archive (install.sh re-run upgrades in place).
set -euo pipefail

if [ $# -ne 2 ]; then
    echo "usage: $0 <version> <rid>" >&2
    exit 2
fi
VERSION="$1"
RID="$2"
if ! [[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]]; then
    echo "ERROR: version '$VERSION' is not X.Y.Z or X.Y.Z-pre" >&2
    exit 2
fi
case "$RID" in
    linux-x64|osx-x64|osx-arm64) ;;
    *) echo "ERROR: unsupported rid '$RID' (linux-x64, osx-x64, osx-arm64)" >&2; exit 2 ;;
esac

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT="$REPO_ROOT/releases"

# Remote hosts are Linux x64 only (WorkspaceConnection.MapArchToRid), so every package embeds the
# linux-x64 payloads and nothing else, as the Windows package does.
BEAGLE_SELF_CONTAINED="${BEAGLE_SELF_CONTAINED:-1}" BEAGLE_VERSION="$VERSION" BEAGLE_RIDS="$RID" BEAGLE_SERVER_RIDS="linux-x64" \
    "$REPO_ROOT/scripts/build.sh" Release

APP="$REPO_ROOT/publish/$RID"
[ -d "$APP" ] || { echo "ERROR: build.sh produced no $APP" >&2; exit 1; }

# Developer ID signing and notarization when the release environment provides the Apple secrets
# (docs/release/signing.md); without them the archive is ad-hoc signed below and says so loudly.
if [ "$(uname -s)" = "Darwin" ] && [ -n "${APPLE_CERT_P12:-}" ]; then
    "$REPO_ROOT/scripts/sign-macos.sh" "$APP"
elif [ "$(uname -s)" = "Darwin" ]; then
    msg="UNSIGNED macOS build: APPLE_CERT_P12 is not set, so BeagleTerm-$RID.tar.gz is ad-hoc signed and not notarized (docs/release/signing.md)"
    if [ -n "${GITHUB_ACTIONS:-}" ]; then echo "::warning title=macOS signing::$msg"; fi
    echo "WARNING: $msg" >&2
fi

# macOS on Apple silicon refuses to load code with no signature at all. The SDK ad-hoc signs the
# apphosts and the Go linker signs bctl, but a native library from a package may arrive
# unsigned; ad-hoc sign whatever does not verify, so the archive never ships a binary the loader
# rejects. This is NOT a Developer ID signature: Gatekeeper still treats the download as
# unidentified (see the install guide), it only keeps the kernel from killing the process.
if [ "$(uname -s)" = "Darwin" ]; then
    echo "==> Checking code signatures"
    while IFS= read -r -d '' f; do
        if file -b "$f" | grep -q 'Mach-O'; then
            if ! codesign --verify "$f" >/dev/null 2>&1; then
                echo "  ad-hoc signing ${f#"$APP"/}"
                codesign --force --sign - "$f"
            fi
        fi
    done < <(find "$APP" -type f \( -perm -u+x -o -name '*.dylib' \) -print0)
fi

mkdir -p "$OUT"
archive="$OUT/BeagleTerm-$RID.tar.gz"
rm -f "$archive"
stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT
# A copy under the archive's top-level name, so `tar xzf` yields one BeagleTerm/ directory.
cp -a "$APP" "$stage/BeagleTerm"
echo "==> Packing $archive"
tar czf "$archive" -C "$stage" BeagleTerm

# Prove the archive, not just the directory it came from: unpack it and verify that copy, artifacts
# only (build.sh already smoke-ran the session server where this machine can run it).
check="$(mktemp -d)"
trap 'rm -rf "$stage" "$check"' EXIT
tar xzf "$archive" -C "$check"
pwsh -NoProfile -File "$REPO_ROOT/scripts/verify-package.ps1" -Path "$check/BeagleTerm" -Rid "$RID" -SkipSmoke

ls -l "$archive"
