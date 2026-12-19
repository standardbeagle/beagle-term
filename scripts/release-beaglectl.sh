#!/usr/bin/env bash
# Build the standalone beaglectl binaries for a release into releases/.
#
#   scripts/release-beaglectl.sh <version>
#
# Produces releases/beaglectl-<goos>-<goarch>[.exe] for linux/amd64, linux/arm64, darwin/amd64,
# darwin/arm64 and windows/amd64, plus install-beaglectl.sh (the one-line installer, which reads
# SHA256SUMS from the same release) and the app's one-line installers, install.sh and install.ps1.
# The release workflow writes SHA256SUMS over every asset.
#
# Static (CGO off) and stamped with the version, the same way scripts/build.sh builds the copy that
# ships inside the app and the host payloads; this is that binary for machines that have neither.
set -euo pipefail

if [ $# -ne 1 ]; then
    echo "usage: $0 <version>" >&2
    exit 2
fi
VERSION="$1"
REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT="$REPO_ROOT/releases"
mkdir -p "$OUT"

for target in linux/amd64 linux/arm64 darwin/amd64 darwin/arm64 windows/amd64; do
    goos="${target%/*}" goarch="${target#*/}"
    name="beaglectl-$goos-$goarch"
    [ "$goos" = windows ] && name="$name.exe"
    echo "==> $name"
    (cd "$REPO_ROOT/tools/beaglectl" && CGO_ENABLED=0 GOOS="$goos" GOARCH="$goarch" \
        go build -trimpath -ldflags "-s -w -X main.version=$VERSION" -o "$OUT/$name" .)
done

cp -f "$REPO_ROOT/scripts/install-beaglectl.sh" "$OUT/install-beaglectl.sh"
# The one-line app installers ride with every release too, so `releases/download/<tag>/install.sh` pins one
# (the README's one-liners take them from main, and they pick the newest release themselves).
cp -f "$REPO_ROOT/scripts/install.sh" "$OUT/install.sh"
cp -f "$REPO_ROOT/scripts/install.ps1" "$OUT/install.ps1"

# The binary this machine can run must report the version it was stamped with.
host="beaglectl-$(go env GOHOSTOS)-$(go env GOHOSTARCH)"
if [ -x "$OUT/$host" ]; then
    got="$("$OUT/$host" version)"
    [ "$got" = "$VERSION" ] || { echo "ERROR: $host version printed '$got', expected '$VERSION'" >&2; exit 1; }
    echo "  $host version: $got"
fi
ls -l "$OUT"/beaglectl-* "$OUT/install-beaglectl.sh" "$OUT/install.sh" "$OUT/install.ps1"
