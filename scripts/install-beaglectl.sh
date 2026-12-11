#!/bin/sh
# Install the standalone beaglectl for this machine from a BeagleTerm release.
#
#   curl -fsSL https://github.com/standardbeagle/beagle-term-releases/releases/latest/download/install-beaglectl.sh | sh
#
# Downloads beaglectl-<os>-<arch> from the release, checks it against the release's SHA256SUMS, and
# installs it as beaglectl in BEAGLECTL_INSTALL_DIR (default ~/.local/bin). Nothing else is touched:
# no shell profile, no sudo. Linux and macOS, x86_64 and arm64; on Windows download
# beaglectl-windows-amd64.exe from the release instead.
#
#   BEAGLECTL_VERSION=v1.2.0      a specific release tag (default: the latest release)
#   BEAGLECTL_INSTALL_DIR=<dir>   where to put it
#   BEAGLECTL_BASE_URL=<url>      where the assets are (default: the public releases repository;
#                                 any curl URL, file:// included)
set -eu

repo="https://github.com/standardbeagle/beagle-term-releases/releases"
version="${BEAGLECTL_VERSION:-latest}"
if [ -n "${BEAGLECTL_BASE_URL:-}" ]; then
    base="$BEAGLECTL_BASE_URL"
elif [ "$version" = latest ]; then
    base="$repo/latest/download"
else
    base="$repo/download/$version"
fi
dest="${BEAGLECTL_INSTALL_DIR:-$HOME/.local/bin}"

fail() { echo "install-beaglectl: $*" >&2; exit 1; }

case "$(uname -s)" in
    Linux) os=linux ;;
    Darwin) os=darwin ;;
    *) fail "unsupported OS $(uname -s); download beaglectl from $repo" ;;
esac
case "$(uname -m)" in
    x86_64|amd64) arch=amd64 ;;
    aarch64|arm64) arch=arm64 ;;
    *) fail "unsupported architecture $(uname -m)" ;;
esac
asset="beaglectl-$os-$arch"

command -v curl >/dev/null 2>&1 || fail "curl is required"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT INT TERM

echo "Downloading $asset from $base"
curl -fsSL "$base/$asset" -o "$tmp/$asset" || fail "could not download $base/$asset"
curl -fsSL "$base/SHA256SUMS" -o "$tmp/SHA256SUMS" || fail "could not download $base/SHA256SUMS"

want="$(awk -v f="$asset" '$2 == f || $2 == "*" f { print $1 }' "$tmp/SHA256SUMS")"
[ -n "$want" ] || fail "SHA256SUMS has no entry for $asset"
if command -v sha256sum >/dev/null 2>&1; then
    got="$(sha256sum "$tmp/$asset" | awk '{ print $1 }')"
else
    got="$(shasum -a 256 "$tmp/$asset" | awk '{ print $1 }')"
fi
[ "$got" = "$want" ] || fail "checksum mismatch for $asset (expected $want, got $got)"

mkdir -p "$dest"
chmod +x "$tmp/$asset"
mv -f "$tmp/$asset" "$dest/beaglectl"
echo "Installed $("$dest/beaglectl" version 2>/dev/null || echo '?') to $dest/beaglectl"
case ":$PATH:" in
    *":$dest:"*) ;;
    *) echo "Note: $dest is not on your PATH." ;;
esac
