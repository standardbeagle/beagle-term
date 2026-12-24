#!/usr/bin/env bash
# Tests for scripts/install-bctl.sh's choice of release, with no network: a fake `curl` on PATH
# answers the GitHub API from a fixture and serves the assets of one release tag only.
#
#   bash scripts/tests/install-bctl.test.sh
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
script="$here/../install-bctl.sh"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

case "$(uname -s)" in Linux) os=linux ;; Darwin) os=darwin ;; *) echo "skip: $(uname -s)"; exit 0 ;; esac
case "$(uname -m)" in x86_64|amd64) arch=amd64 ;; aarch64|arm64) arch=arm64 ;; *) echo "skip: $(uname -m)"; exit 0 ;; esac
asset="bctl-$os-$arch"

# The release's assets: a bctl that prints its version, and SHA256SUMS over it.
mkdir -p "$work/assets"
printf '#!/bin/sh\necho 1.2.0-beta.1\n' > "$work/assets/$asset"
( cd "$work/assets" && if command -v sha256sum >/dev/null; then sha256sum "$asset"; else shasum -a 256 "$asset"; fi > SHA256SUMS )

# The API answer when the only release is a prerelease (pretty-printed, as GitHub sends it).
cat > "$work/only-prerelease.json" <<'JSON'
[
  {
    "url": "https://api.github.com/repos/standardbeagle/beagle-term-releases/releases/1",
    "author": { "login": "someone" },
    "tag_name": "v1.2.0-beta.1",
    "name": "BeagleTerm 1.2.0-beta.1",
    "draft": false,
    "prerelease": true
  }
]
JSON

# A fake curl: logs every URL, answers the API from $FAKE_API (missing = HTTP error), and serves
# $work/assets only under releases/download/$FAKE_TAG/.
mkdir -p "$work/bin"
cat > "$work/bin/curl" <<CURL
#!/usr/bin/env bash
out=""; url=""
while [ \$# -gt 0 ]; do
  case "\$1" in
    -o) out="\$2"; shift 2 ;;
    -H) shift 2 ;;
    -*) shift ;;
    *) url="\$1"; shift ;;
  esac
done
echo "\$url" >> "$work/curl.log"
emit() { if [ -n "\$out" ]; then cat "\$1" > "\$out"; else cat "\$1"; fi; }
case "\$url" in
  https://api.github.com/*) [ -n "\${FAKE_API:-}" ] && [ -f "\$FAKE_API" ] || exit 22; emit "\$FAKE_API" ;;
  https://github.com/standardbeagle/beagle-term-releases/releases.atom) [ -n "\${FAKE_FEED:-}" ] && [ -f "\$FAKE_FEED" ] || exit 22; emit "\$FAKE_FEED" ;;
  */releases/download/"\$FAKE_TAG"/*) f="$work/assets/\${url##*/}"; [ -f "\$f" ] || exit 22; emit "\$f" ;;
  *) exit 22 ;;
esac
CURL
chmod +x "$work/bin/curl"

pass=0
ok() { echo "ok - $1"; pass=$((pass + 1)); }
no() { echo "not ok - $1"; [ -f "$work/out" ] && sed 's/^/    /' "$work/out"; exit 1; }
run() { # run <case-dir> [VAR=value ...]
  local dir="$work/$1"; shift
  rm -f "$work/curl.log"; mkdir -p "$dir"
  env -u BCTL_VERSION -u BCTL_BASE_URL -u BEAGLECTL_VERSION -u BEAGLECTL_BASE_URL -u BEAGLECTL_INSTALL_DIR PATH="$work/bin:$PATH" FAKE_TAG=v1.2.0-beta.1 \
    BCTL_INSTALL_DIR="$dir" "$@" sh "$script" > "$work/out" 2>&1
}

# 1. No version, the only release is a prerelease: it is found and installed from its tag.
if run c1 FAKE_API="$work/only-prerelease.json"; then
  grep -q 'releases/download/v1.2.0-beta.1/bctl-' "$work/curl.log" || no "1: did not download from the prerelease tag"
  grep -q '/latest/' "$work/curl.log" && no "1: asked releases/latest"
  [ "$("$work/c1/bctl")" = 1.2.0-beta.1 ] || no "1: installed binary does not run"
  ok "no version + only a prerelease -> installs v1.2.0-beta.1"
else no "1: install failed"; fi

# 2. Compact JSON (no newlines) reads the same.
tr -d '\n' < "$work/only-prerelease.json" > "$work/compact.json"
if run c2 FAKE_API="$work/compact.json"; then ok "compact API JSON -> same tag"; else no "2: compact JSON failed"; fi

# 3. The API cannot be read: a clear error that names BCTL_VERSION, nothing installed.
if run c3; then no "3: succeeded without a release list"; fi
grep -q 'BCTL_VERSION' "$work/out" || no "3: error does not name BCTL_VERSION"
[ ! -e "$work/c3/bctl" ] || no "3: installed something"
ok "API unreachable -> error naming BCTL_VERSION"

# 3b. The API refuses (its hourly allowance is used up): the release feed names the newest tag.
echo '<feed><link href="https://github.com/standardbeagle/beagle-term-releases/releases"/><entry><link rel="alternate" href="https://github.com/standardbeagle/beagle-term-releases/releases/tag/v1.2.0-beta.1"/></entry><entry><link rel="alternate" href="https://github.com/standardbeagle/beagle-term-releases/releases/tag/v1.1.0"/></entry></feed>' > "$work/feed.atom"
run c3b FAKE_FEED="$work/feed.atom" || no "3b: failed although the release feed answered"
[ "$("$work/c3b/bctl")" = 1.2.0-beta.1 ] || no "3b: did not install the feed's newest tag"
ok "API refused -> newest tag from the release feed"

# 4. An empty list (no release at all) is the same clear error.
echo '[]' > "$work/empty.json"
if run c4 FAKE_API="$work/empty.json"; then no "4: succeeded with no releases"; fi
grep -q 'BCTL_VERSION' "$work/out" || no "4: error does not name BCTL_VERSION"
ok "no releases -> error naming BCTL_VERSION"

# 5. An explicit version never asks the API.
if run c5 BCTL_VERSION=v1.2.0-beta.1; then
  grep -q api.github.com "$work/curl.log" && no "5: asked the API although a version was given"
  ok "BCTL_VERSION given -> API not asked"
else no "5: explicit version failed"; fi

# 6. BCTL_BASE_URL (the installer smoke's file:// path) never asks the API either.
if run c6 BCTL_BASE_URL="https://example.invalid/releases/download/v1.2.0-beta.1"; then
  grep -q api.github.com "$work/curl.log" && no "6: asked the API although a base URL was given"
  ok "BCTL_BASE_URL given -> API not asked"
else no "6: base URL failed"; fi

# 7. The old BEAGLECTL_ names still work when the BCTL_ ones are not set.
rm -f "$work/curl.log"
if env -u BCTL_VERSION -u BCTL_INSTALL_DIR -u BCTL_BASE_URL PATH="$work/bin:$PATH" FAKE_TAG=v1.2.0-beta.1 \
    BEAGLECTL_VERSION=v1.2.0-beta.1 BEAGLECTL_INSTALL_DIR="$work/c7-old" sh "$script" > "$work/out" 2>&1; then
  grep -q api.github.com "$work/curl.log" && no "7: asked the API although BEAGLECTL_VERSION was given"
  [ -x "$work/c7-old/bctl" ] || no "7: BEAGLECTL_INSTALL_DIR was not honoured"
  ok "BEAGLECTL_VERSION / BEAGLECTL_INSTALL_DIR still read"
else no "7: old variable names failed"; fi

# 8. A beaglectl an earlier install left behind becomes a link to bctl; none is made where there was none.
mkdir -p "$work/c8"; printf '#!/bin/sh\necho old\n' > "$work/c8/beaglectl"; chmod +x "$work/c8/beaglectl"
if run c8 BCTL_VERSION=v1.2.0-beta.1; then
  [ -L "$work/c8/beaglectl" ] || no "8: the old beaglectl was not replaced by a link"
  [ "$("$work/c8/beaglectl")" = 1.2.0-beta.1 ] || no "8: beaglectl does not run bctl"
  [ ! -e "$work/c5/beaglectl" ] || no "8: made a beaglectl where none was"
  ok "an old beaglectl -> link to bctl; none made otherwise"
else no "8: upgrade over beaglectl failed"; fi

echo "# $pass passed"
