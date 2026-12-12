#!/bin/sh
# Install the standalone beaglectl for this machine from a BeagleTerm release.
#
#   curl -fsSL https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/install-beaglectl.sh | sh
#
# Downloads beaglectl-<os>-<arch> from the release, checks it against the release's SHA256SUMS, and
# installs it as beaglectl in BEAGLECTL_INSTALL_DIR (default ~/.local/bin). Nothing else is touched:
# no shell profile, no sudo. Linux and macOS, x86_64 and arm64; on Windows download
# beaglectl-windows-amd64.exe from the release instead.
#
#   BEAGLECTL_VERSION=v1.2.0      a specific release tag (default: the newest release, a beta
#                                 included)
#   BEAGLECTL_INSTALL_DIR=<dir>   where to put it
#   BEAGLECTL_BASE_URL=<url>      where the assets are (default: the public releases repository;
#                                 any curl URL, file:// included). Set, it is used as is and no
#                                 version is looked up.
#   BEAGLECTL_API_URL=<url>       the release list the default version is read from (for tests)
set -eu

repo="https://github.com/standardbeagle/beagle-term-releases/releases"
# The newest release, prerelease included. GitHub's releases/latest skips prereleases, so it answers
# 404 while every release is a beta.
# TODO(first stable release): decide whether the default stays "newest of any kind" or becomes
# releases/latest (stable only), and say which in site/guide/src/content/docs/install.md.
api="${BEAGLECTL_API_URL:-https://api.github.com/repos/standardbeagle/beagle-term-releases/releases?per_page=1}"
version="${BEAGLECTL_VERSION:-}"
dest="${BEAGLECTL_INSTALL_DIR:-$HOME/.local/bin}"

fail() { echo "install-beaglectl: $*" >&2; exit 1; }
command -v curl >/dev/null 2>&1 || fail "curl is required"

if [ -n "${BEAGLECTL_BASE_URL:-}" ]; then
    base="$BEAGLECTL_BASE_URL"
else
    if [ -z "$version" ] || [ "$version" = latest ]; then
        # The first "tag_name" in the list is the newest release's. No jq; compact or pretty JSON alike.
        version="$(curl -fsSL -H 'Accept: application/vnd.github+json' "$api" 2>/dev/null \
            | grep -o '"tag_name"[[:space:]]*:[[:space:]]*"[^"]*"' | head -n 1 \
            | sed 's/.*"\([^"]*\)"$/\1/')" || version=""
        [ -n "$version" ] || fail "could not find the newest release at $api (offline, or GitHub's rate limit?). Set BEAGLECTL_VERSION to a release tag, e.g. BEAGLECTL_VERSION=v1.2.0-beta.1; the tags are listed at $repo"
        echo "Newest release: $version"
    fi
    base="$repo/download/$version"
fi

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
