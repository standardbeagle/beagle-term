#!/bin/sh
# Install the standalone bctl (pronounced "beagle control", or "B control") for this machine from a
# BeagleTerm release.
#
#   curl -fsSL https://github.com/standardbeagle/beagle-term-releases/releases/download/<tag>/install-bctl.sh | sh
#
# Downloads bctl-<os>-<arch> from the release, checks it against the release's SHA256SUMS, and
# installs it as bctl in BCTL_INSTALL_DIR (default ~/.local/bin). Nothing else is touched:
# no shell profile, no sudo. Linux and macOS, x86_64 and arm64; on Windows download
# bctl-windows-amd64.exe from the release instead.
#
# The tool used to be called beaglectl. A beaglectl an earlier run of this installer left in the same
# directory is replaced by a link to bctl, so scripts that still say beaglectl keep working.
#
#   BCTL_VERSION=v1.2.0      a specific release tag (default: the newest release, a beta included)
#   BCTL_INSTALL_DIR=<dir>   where to put it
#   BCTL_BASE_URL=<url>      where the assets are (default: the public releases repository;
#                            any curl URL, file:// included). Set, it is used as is and no
#                            version is looked up.
#   BCTL_API_URL=<url>       the release list the default version is read from (for tests)
# Each is still read under its old BEAGLECTL_ name when the BCTL_ one is not set.
set -eu

repo="https://github.com/standardbeagle/beagle-term-releases/releases"
# The newest release, prerelease included. GitHub's releases/latest skips prereleases, so it answers
# 404 while every release is a beta.
# TODO(first stable release): decide whether the default stays "newest of any kind" or becomes
# releases/latest (stable only), and say which in site/src/content/docs/guide/install.md.
api="${BCTL_API_URL:-${BEAGLECTL_API_URL:-https://api.github.com/repos/standardbeagle/beagle-term-releases/releases?per_page=1}}"
version="${BCTL_VERSION:-${BEAGLECTL_VERSION:-}}"
dest="${BCTL_INSTALL_DIR:-${BEAGLECTL_INSTALL_DIR:-$HOME/.local/bin}}"
base_url="${BCTL_BASE_URL:-${BEAGLECTL_BASE_URL:-}}"

fail() { echo "install-bctl: $*" >&2; exit 1; }
command -v curl >/dev/null 2>&1 || fail "curl is required"

if [ -n "$base_url" ]; then
    base="$base_url"
else
    if [ -z "$version" ] || [ "$version" = latest ]; then
        # The first "tag_name" in the list is the newest release's. No jq; compact or pretty JSON alike.
        version="$(curl -fsSL -H 'Accept: application/vnd.github+json' "$api" 2>/dev/null \
            | grep -o '"tag_name"[[:space:]]*:[[:space:]]*"[^"]*"' | head -n 1 \
            | sed 's/.*"\([^"]*\)"$/\1/')" || version=""
        # The API allows 60 anonymous requests an hour per address, which people behind one address share.
        # The release feed has no such limit and names the tags, newest first.
        [ -n "$version" ] || version="$(curl -fsSL "$repo.atom" 2>/dev/null \
            | grep -o 'href="[^"]*/releases/tag/[^"]*"' | head -n 1 \
            | sed 's#.*/releases/tag/\([^"]*\)"#\1#')" || version=""
        [ -n "$version" ] || fail "could not find the newest release at $api or $repo.atom (offline, or GitHub's rate limit?). Set BCTL_VERSION to a release tag, e.g. BCTL_VERSION=v1.2.0-beta.1; the tags are listed at $repo"
        echo "Newest release: $version"
    fi
    base="$repo/download/$version"
fi

case "$(uname -s)" in
    Linux) os=linux ;;
    Darwin) os=darwin ;;
    *) fail "unsupported OS $(uname -s); download bctl from $repo" ;;
esac
case "$(uname -m)" in
    x86_64|amd64) arch=amd64 ;;
    aarch64|arm64) arch=arm64 ;;
    *) fail "unsupported architecture $(uname -m)" ;;
esac
asset="bctl-$os-$arch"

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
mv -f "$tmp/$asset" "$dest/bctl"
echo "Installed $("$dest/bctl" version 2>/dev/null || echo '?') to $dest/bctl"
# The old name, only where this installer put it before: callers of beaglectl keep working.
if [ -f "$dest/beaglectl" ] && [ ! -L "$dest/beaglectl" ]; then
    ln -sf bctl "$dest/beaglectl"
    echo "Replaced $dest/beaglectl (the old name) with a link to bctl; move scripts that use it to bctl."
fi
case ":$PATH:" in
    *":$dest:"*) ;;
    *) echo "Note: $dest is not on your PATH." ;;
esac
