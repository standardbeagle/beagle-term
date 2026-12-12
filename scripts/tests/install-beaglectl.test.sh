#!/usr/bin/env bash
# Tests for scripts/install-beaglectl.sh's choice of release, with no network: a fake `curl` on PATH
# answers the GitHub API from a fixture and serves the assets of one release tag only.
#
#   bash scripts/tests/install-beaglectl.test.sh
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
script="$here/../install-beaglectl.sh"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

case "$(uname -s)" in Linux) os=linux ;; Darwin) os=darwin ;; *) echo "skip: $(uname -s)"; exit 0 ;; esac
case "$(uname -m)" in x86_64|amd64) arch=amd64 ;; aarch64|arm64) arch=arm64 ;; *) echo "skip: $(uname -m)"; exit 0 ;; esac
asset="beaglectl-$os-$arch"

# The release's assets: a beaglectl that prints its version, and SHA256SUMS over it.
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
  env -u BEAGLECTL_VERSION -u BEAGLECTL_BASE_URL PATH="$work/bin:$PATH" FAKE_TAG=v1.2.0-beta.1 \
    BEAGLECTL_INSTALL_DIR="$dir" "$@" sh "$script" > "$work/out" 2>&1
}

# 1. No version, the only release is a prerelease: it is found and installed from its tag.
if run c1 FAKE_API="$work/only-prerelease.json"; then
  grep -q 'releases/download/v1.2.0-beta.1/beaglectl-' "$work/curl.log" || no "1: did not download from the prerelease tag"
  grep -q '/latest/' "$work/curl.log" && no "1: asked releases/latest"
  [ "$("$work/c1/beaglectl")" = 1.2.0-beta.1 ] || no "1: installed binary does not run"
  ok "no version + only a prerelease -> installs v1.2.0-beta.1"
else no "1: install failed"; fi

# 2. Compact JSON (no newlines) reads the same.
tr -d '\n' < "$work/only-prerelease.json" > "$work/compact.json"
if run c2 FAKE_API="$work/compact.json"; then ok "compact API JSON -> same tag"; else no "2: compact JSON failed"; fi

# 3. The API cannot be read: a clear error that names BEAGLECTL_VERSION, nothing installed.
if run c3; then no "3: succeeded without a release list"; fi
grep -q 'BEAGLECTL_VERSION' "$work/out" || no "3: error does not name BEAGLECTL_VERSION"
[ ! -e "$work/c3/beaglectl" ] || no "3: installed something"
ok "API unreachable -> error naming BEAGLECTL_VERSION"

# 4. An empty list (no release at all) is the same clear error.
echo '[]' > "$work/empty.json"
if run c4 FAKE_API="$work/empty.json"; then no "4: succeeded with no releases"; fi
grep -q 'BEAGLECTL_VERSION' "$work/out" || no "4: error does not name BEAGLECTL_VERSION"
ok "no releases -> error naming BEAGLECTL_VERSION"

# 5. An explicit version never asks the API.
if run c5 BEAGLECTL_VERSION=v1.2.0-beta.1; then
  grep -q api.github.com "$work/curl.log" && no "5: asked the API although a version was given"
  ok "BEAGLECTL_VERSION given -> API not asked"
else no "5: explicit version failed"; fi

# 6. BEAGLECTL_BASE_URL (the installer smoke's file:// path) never asks the API either.
if run c6 BEAGLECTL_BASE_URL="https://example.invalid/releases/download/v1.2.0-beta.1"; then
  grep -q api.github.com "$work/curl.log" && no "6: asked the API although a base URL was given"
  ok "BEAGLECTL_BASE_URL given -> API not asked"
else no "6: base URL failed"; fi

echo "# $pass passed"
