#!/usr/bin/env bash
# Tests for scripts/install.sh with no network: a fake `curl` on PATH answers the GitHub API from a fixture
# and serves fake release archives (a tiny BeagleTerm/ tree) per tag. HOME is a temp directory, so nothing
# of the machine running this is touched.
#
#   bash scripts/tests/install.test.sh
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
script="$here/../install.sh"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

case "$(uname -s)-$(uname -m)" in
  Linux-x86_64) rid=linux-x64 ;;
  Darwin-arm64) rid=osx-arm64 ;;
  Darwin-x86_64) rid=osx-x64 ;;
  *) echo "skip: $(uname -s)-$(uname -m)"; exit 0 ;;
esac
asset="BeagleTerm-$rid.tar.gz"
sha() { if command -v sha256sum >/dev/null; then sha256sum "$@"; else shasum -a 256 "$@"; fi; }

# make_release <tag> <self-contained 0|1> [extra-file]: a release directory with the archive and SHA256SUMS.
make_release() {
  local tag="$1" sc="$2" extra="${3:-}" d="$work/rel/$1" t
  t="$(mktemp -d)"; mkdir -p "$t/BeagleTerm" "$d"
  printf '#!/bin/sh\necho "BeagleTerm %s"\n' "$tag" > "$t/BeagleTerm/BeagleTerm"
  printf '#!/bin/sh\necho "%s"\n' "${tag#v}" > "$t/BeagleTerm/bctl"
  printf '#!/bin/sh\nexec "$(dirname "$0")/bctl" "$@"\n' > "$t/BeagleTerm/beaglectl"
  chmod +x "$t/BeagleTerm/BeagleTerm" "$t/BeagleTerm/bctl" "$t/BeagleTerm/beaglectl"
  [ "$sc" = 1 ] && : > "$t/BeagleTerm/libcoreclr.so" && : > "$t/BeagleTerm/libcoreclr.dylib"
  [ -n "$extra" ] && : > "$t/BeagleTerm/$extra"
  tar czf "$d/$asset" -C "$t" BeagleTerm
  ( cd "$d" && sha "$asset" > SHA256SUMS )
  rm -rf "$t"
}
make_release v1.2.0-beta.2 1 only-in-beta2
make_release v1.2.0-beta.3 1
make_release v1.2.0-beta.1 0
# A release whose SHA256SUMS does not match its archive.
make_release v6.6.6 1; echo "0000000000000000000000000000000000000000000000000000000000000000  $asset" > "$work/rel/v6.6.6/SHA256SUMS"

# Newest first; the newest (v1.3.0-beta.1) has no archive for any platform, as a Windows-only release would not.
api_json() {
  cat <<JSON
[
  { "tag_name": "v1.3.0-beta.1", "prerelease": true,
    "assets": [ { "name": "BeagleTerm-beta-win-Setup.exe",
      "browser_download_url": "https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.3.0-beta.1/BeagleTerm-beta-win-Setup.exe" } ] },
  { "tag_name": "v1.2.0-beta.3", "prerelease": true,
    "assets": [ { "name": "$asset",
      "browser_download_url": "https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.3/$asset" } ] },
  { "tag_name": "v1.2.0-beta.2", "prerelease": true,
    "assets": [ { "name": "$asset",
      "browser_download_url": "https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.2/$asset" } ] }
]
JSON
}
api_json > "$work/api.json"
tr -d '\n' < "$work/api.json" > "$work/api-compact.json"

# The release feed of the same three releases: tags only, newest first.
{
  echo '<feed><link type="text/html" rel="alternate" href="https://github.com/standardbeagle/beagle-term-releases/releases"/>'
  for t in v1.3.0-beta.1 v1.2.0-beta.3 v1.2.0-beta.2; do
    echo "<entry><link rel=\"alternate\" type=\"text/html\" href=\"https://github.com/standardbeagle/beagle-term-releases/releases/tag/$t\"/></entry>"
  done
  echo '</feed>'
} > "$work/feed.atom"

# A fake .NET installer: dotnet-install.sh that makes ~/.dotnet/dotnet answer --list-runtimes.
cat > "$work/dotnet-install.sh" <<'SH'
#!/usr/bin/env bash
dir=""; while [ $# -gt 0 ]; do [ "$1" = --install-dir ] && dir="$2"; shift; done
mkdir -p "$dir"; printf '#!/bin/sh\necho "Microsoft.NETCore.App 10.0.1 [%s/shared/Microsoft.NETCore.App]"\n' "$dir" > "$dir/dotnet"; chmod +x "$dir/dotnet"
SH

mkdir -p "$work/bin"
cat > "$work/bin/curl" <<CURL
#!/usr/bin/env bash
out=""; url=""
while [ \$# -gt 0 ]; do
  case "\$1" in
    -o) out="\$2"; shift 2 ;;
    -H|--retry) shift 2 ;;
    -*) shift ;;
    *) url="\$1"; shift ;;
  esac
done
echo "\$url" >> "$work/curl.log"
emit() { if [ -n "\$out" ]; then cat "\$1" > "\$out"; else cat "\$1"; fi; }
case "\$url" in
  https://api.github.com/*) [ -n "\${FAKE_API:-}" ] && [ -f "\$FAKE_API" ] || exit 22; emit "\$FAKE_API" ;;
  https://github.com/standardbeagle/beagle-term-releases/releases.atom) [ -n "\${FAKE_FEED:-}" ] && [ -f "\$FAKE_FEED" ] || exit 22; emit "\$FAKE_FEED" ;;
  https://dot.net/v1/dotnet-install.sh) emit "$work/dotnet-install.sh" ;;
  */releases/download/*/*) t="\${url%/*}"; t="\${t##*/}"; f="$work/rel/\$t/\${url##*/}"; [ -f "\$f" ] || exit 22; emit "\$f" ;;
  *) exit 22 ;;
esac
CURL
chmod +x "$work/bin/curl"
# The test host's own dotnet must not satisfy the framework-dependent case.
for t in dotnet; do printf '#!/bin/sh\nexit 1\n' > "$work/bin/$t"; chmod +x "$work/bin/$t"; done

pass=0
ok() { echo "ok - $1"; pass=$((pass + 1)); }
no() { echo "not ok - $1"; [ -f "$work/out" ] && sed 's/^/    /' "$work/out"; exit 1; }
# run <home> [VAR=value ...] -- [install.sh args]
run() {
  local h="$work/$1"; shift
  local envs=(); while [ $# -gt 0 ] && [ "$1" != -- ]; do envs+=("$1"); shift; done; [ "${1:-}" = -- ] && shift
  rm -f "$work/curl.log"; mkdir -p "$h"
  env -i HOME="$h" PATH="$work/bin:/usr/bin:/bin:/usr/sbin:/sbin" SHELL=/bin/bash TMPDIR="$work" \
    ${envs[@]+"${envs[@]}"} sh "$script" --no-launch "$@" > "$work/out" 2>&1
}
app() { echo "$work/$1/.local/opt/BeagleTerm"; }

# 1. A fresh install: newest release that carries this platform's archive, launchers, PATH line, menu entry.
if run h1 FAKE_API="$work/api.json"; then
  grep -q "releases/download/v1.2.0-beta.3/$asset" "$work/curl.log" || no "1: did not take v1.2.0-beta.3"
  grep -q '/latest/' "$work/curl.log" && no "1: asked releases/latest"
  [ "$("$(app h1)/BeagleTerm")" = "BeagleTerm v1.2.0-beta.3" ] || no "1: app not installed"
  [ "$("$work/h1/.local/bin/beagleterm")" = "BeagleTerm v1.2.0-beta.3" ] || no "1: beagleterm launcher does not start the app"
  [ "$("$work/h1/.local/bin/bctl")" = "1.2.0-beta.3" ] || no "1: bctl link"
  [ "$("$work/h1/.local/bin/beaglectl")" = "1.2.0-beta.3" ] || no "1: beaglectl (old name) link"
  grep -q 'Added by the BeagleTerm installer' "$work/h1/.bashrc" "$work/h1/.bash_profile" 2>/dev/null || no "1: no PATH line in the shell startup file"
  if [ "${rid%%-*}" = linux ]; then grep -q "Exec=$work/h1/.local/bin/beagleterm" "$work/h1/.local/share/applications/beagleterm.desktop" || no "1: .desktop entry"
  else [ -x "$work/h1/Applications/BeagleTerm.app/Contents/MacOS/BeagleTerm" ] || no "1: macOS launcher bundle"; fi
  grep -q dot.net "$work/curl.log" && no "1: fetched .NET for a self-contained archive"
  ls -a "$work/h1/.local/opt" | grep -q '^\.BeagleTerm\.' && no "1: left a staging directory"
  ok "fresh install -> newest release with this platform's archive, launchers, PATH, menu entry"
else no "1: install failed"; fi

# 2. Re-run with an older version and then the newer: an upgrade replaces the directory whole, PATH line once.
run h1 FAKE_API="$work/api.json" -- --version v1.2.0-beta.2 || no "2: --version install failed"
[ -e "$(app h1)/only-in-beta2" ] || no "2: beta.2 not installed"
run h1 FAKE_API="$work/api.json" || no "2: upgrade failed"
[ -e "$(app h1)/only-in-beta2" ] && no "2: upgrade left the old version's files"
[ "$(cat "$work/h1/.bashrc" "$work/h1/.bash_profile" 2>/dev/null | grep -c 'Added by the BeagleTerm installer')" = 1 ] || no "2: PATH line duplicated"
ok "re-run upgrades in place, old files gone, PATH line added once"

# 3. Compact API JSON reads the same.
run h3 FAKE_API="$work/api-compact.json" || no "3: compact JSON failed"
grep -q "v1.2.0-beta.3/$asset" "$work/curl.log" || no "3: wrong tag from compact JSON"
ok "compact API JSON -> same release"

# 4. A checksum mismatch installs nothing and keeps the previous install.
if run h1 FAKE_API="$work/api.json" -- --version v6.6.6; then no "4: accepted a bad checksum"; fi
grep -q 'checksum mismatch' "$work/out" || no "4: no checksum message"
[ "$("$(app h1)/BeagleTerm")" = "BeagleTerm v1.2.0-beta.3" ] || no "4: previous install damaged"
ok "checksum mismatch -> refused, previous install intact"

# 5. --dry-run writes nothing.
run h5 FAKE_API="$work/api.json" -- --dry-run || no "5: dry run failed"
[ -z "$(ls -A "$work/h5")" ] || no "5: dry run wrote $(ls -A "$work/h5")"
grep -q "$asset" "$work/curl.log" && no "5: dry run downloaded the archive"
ok "--dry-run -> nothing written or downloaded"

# 6. No release list: a clear error that names --version.
if run h6; then no "6: succeeded without a release list"; fi
grep -q -- '--version' "$work/out" || no "6: error does not name --version"
ok "API unreachable -> error naming --version"

# 6b. The API refuses (its hourly allowance is used up): the feed's newest release with this archive is taken.
run h6b FAKE_FEED="$work/feed.atom" || no "6b: failed although the release feed answered"
[ "$("$(app h6b)/BeagleTerm")" = "BeagleTerm v1.2.0-beta.3" ] || no "6b: did not install v1.2.0-beta.3"
ok "API refused -> newest release with this platform's archive, from the release feed"

# 7. A framework-dependent archive (v1.2.0-beta.1) gets the .NET runtime in ~/.dotnet and a launcher that uses it.
run h7 FAKE_API="$work/api.json" -- --version 1.2.0-beta.1 || no "7: FD install failed"
grep -q 'dot.net/v1/dotnet-install.sh' "$work/curl.log" || no "7: did not fetch dotnet-install.sh"
[ -x "$work/h7/.dotnet/dotnet" ] || no "7: .NET not installed into ~/.dotnet"
grep -q "DOTNET_ROOT=\"$work/h7/.dotnet\"" "$work/h7/.local/bin/beagleterm" || no "7: launcher does not set DOTNET_ROOT"
ok "framework-dependent archive -> .NET runtime into ~/.dotnet, launcher sets DOTNET_ROOT"

# 8. BEAGLETERM_BASE_URL (the installer smoke's file:// path) never asks the API.
run h8 BEAGLETERM_BASE_URL="https://example.invalid/releases/download/v1.2.0-beta.2" || no "8: base URL failed"
grep -q api.github.com "$work/curl.log" && no "8: asked the API although a base URL was given"
ok "BEAGLETERM_BASE_URL -> API not asked"

# 9. --no-modify-path leaves shell startup files alone.
run h9 FAKE_API="$work/api.json" -- --no-modify-path || no "9: failed"
ls "$work/h9"/.bashrc "$work/h9"/.bash_profile "$work/h9"/.profile >/dev/null 2>&1 && no "9: wrote a startup file"
ok "--no-modify-path -> no startup file written"

# 10. --uninstall removes the app, launchers and menu entry, and keeps data.
mkdir -p "$work/h1/.config/beagleterm" && : > "$work/h1/.config/beagleterm/sessions.db"
run h1 -- --uninstall || no "10: uninstall failed"
[ -e "$(app h1)" ] && no "10: app still there"
[ -e "$work/h1/.local/bin/beagleterm" ] || [ -L "$work/h1/.local/bin/bctl" ] || [ -L "$work/h1/.local/bin/beaglectl" ] && no "10: launchers still there"
[ -e "$work/h1/.local/share/applications/beagleterm.desktop" ] && no "10: menu entry still there"
[ -f "$work/h1/.config/beagleterm/sessions.db" ] || no "10: removed user data"
ok "--uninstall -> app, launchers, menu entry gone; data kept"

echo "# $pass passed"
