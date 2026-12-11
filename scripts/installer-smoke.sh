#!/usr/bin/env bash
# Install a Linux or macOS release the way the install guide tells users to, then prove it works.
#
#   scripts/installer-smoke.sh <assets-dir> [<expected-version>]
#
# <assets-dir> holds the release assets: BeagleTerm-<rid>.tar.gz, beaglectl-<os>-<arch>,
# install-beaglectl.sh and SHA256SUMS (a published release's, or a release dry run's artifacts).
# The machine must already have what the guide lists as prerequisites (the .NET 10 runtime with
# `dotnet` on PATH, and on Linux WebKitGTK 4.1 and a display); .github/workflows/installer-smoke.yml
# installs them with the guide's own commands before calling this.
#
# Linux also needs xdotool (and ImageMagick's `import` for screenshots) to drive the window.
#
# Checks, each a failure if it does not hold:
#   1. the archive matches SHA256SUMS, and unpacks into ~/.local/opt/BeagleTerm (the guide's path)
#   2. the packaged beaglectl runs (`beaglectl version`)
#   3. the app starts and stays up
#   4. its local session server comes up (`beaglectl capabilities --json`: daemon reachable)
#   5. a PowerShell command runs through it: typed into the window's prompt as a user would, which
#      opens a local PowerShell session, then `beaglectl exec` (-> the window -> the session server)
#   6. the standalone beaglectl installs with install-beaglectl.sh and runs, and the host's raw
#      beaglectl-<os>-<arch> runs
#
# SMOKE_QUARANTINE=1 (macOS) marks the archive as a browser download first, records what Gatekeeper
# does with it, and then applies the guide's workaround (`xattr -dr com.apple.quarantine`). That is
# what a user who downloads with Safari or Chrome meets; `curl` sets no quarantine.
#
# Writes logs and screenshots to SMOKE_OUT (default ./smoke-out) for the workflow to upload.
set -euo pipefail

ASSETS="$(cd "${1:?usage: $0 <assets-dir> [<expected-version>]}" && pwd)"
EXPECT="${2:-}"
OUT="${SMOKE_OUT:-$PWD/smoke-out}"
mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"
PREFIX="$HOME/.local/opt"
APP="$PREFIX/BeagleTerm"

case "$(uname -s)-$(uname -m)" in
    Linux-x86_64)  rid=linux-x64;  goos=linux;  goarch=amd64 ;;
    Darwin-arm64)  rid=osx-arm64;  goos=darwin; goarch=arm64 ;;
    Darwin-x86_64) rid=osx-x64;    goos=darwin; goarch=amd64 ;;
    *) echo "unsupported host $(uname -s)-$(uname -m)" >&2; exit 2 ;;
esac

step() { echo; echo "=== $*"; }
fail() { echo "SMOKE FAILED: $*" >&2; exit 1; }
sha256() { if command -v sha256sum >/dev/null 2>&1; then sha256sum "$1" | awk '{print $1}'; else shasum -a 256 "$1" | awk '{print $1}'; fi; }
# Run with a time limit; macOS has no timeout(1).
limit() { local s="$1"; shift; perl -e 'alarm shift; exec @ARGV or die "exec: $!"' "$s" "$@"; }
# Evidence for a human, never a verdict: the whole screen as the user would see it.
shot() {
    if [ "$(uname -s)" = Darwin ]; then screencapture -x "$OUT/$1.png" 2>/dev/null || true
    elif command -v import >/dev/null 2>&1; then import -window root "$OUT/$1.png" 2>/dev/null || true
    fi
}

# Every app location under OUT so the logs can be uploaded; nothing else on the machine steers it.
export BEAGLE_LOG_DIR="$OUT/logs"
export BEAGLE_CRASH_DIR="$OUT/crash"
export BEAGLE_UPDATE=off
mkdir -p "$BEAGLE_LOG_DIR" "$BEAGLE_CRASH_DIR"

archive="$ASSETS/BeagleTerm-$rid.tar.gz"
step "1. archive $rid: checksum and install into $APP"
[ -f "$archive" ] || fail "no $archive"
want="$(awk -v f="BeagleTerm-$rid.tar.gz" '$2 == f || $2 == "*" f {print $1}' "$ASSETS/SHA256SUMS")"
[ -n "$want" ] || fail "SHA256SUMS has no entry for BeagleTerm-$rid.tar.gz"
[ "$(sha256 "$archive")" = "$want" ] || fail "BeagleTerm-$rid.tar.gz does not match SHA256SUMS"
echo "checksum ok"

if [ "${SMOKE_QUARANTINE:-}" = "1" ] && [ "$goos" = darwin ]; then
    # What Safari/Chrome write on a download. Archive Utility and bsdtar carry it onto what they unpack.
    xattr -w com.apple.quarantine "0083;$(printf '%x' "$(date +%s)");Safari;$(uuidgen)" "$archive"
    echo "quarantine set on the archive: $(xattr -p com.apple.quarantine "$archive")"
fi

rm -rf "$APP"
mkdir -p "$PREFIX"
tar xzf "$archive" -C "$PREFIX"
[ -x "$APP/BeagleTerm" ] || fail "$APP/BeagleTerm missing or not executable after unpacking"

if [ "${SMOKE_QUARANTINE:-}" = "1" ] && [ "$goos" = darwin ]; then
    step "1b. Gatekeeper on a quarantined, unsigned download"
    {
        echo "spctl --status: $(spctl --status 2>&1 || true)"
        echo "quarantine on BeagleTerm after unpacking: $(xattr -p com.apple.quarantine "$APP/BeagleTerm" 2>&1 || echo none)"
        echo "spctl --assess BeagleTerm: $(spctl --assess --type execute -vv "$APP/BeagleTerm" 2>&1 || true)"
        echo "codesign -dv BeagleTerm: $(codesign -dv "$APP/BeagleTerm" 2>&1 | tr '\n' ' ' || true)"
        # A blocked binary is killed by the system (or waits on a dialog nobody can answer: hence the limit).
        if limit 20 "$APP/beaglectl" version >/dev/null 2>&1; then
            echo "quarantined beaglectl: ran"
        else
            echo "quarantined beaglectl: BLOCKED (exit $?)"
        fi
    } 2>&1 | tee "$OUT/gatekeeper.txt"
    step "1c. the guide's workaround: xattr -dr com.apple.quarantine"
    xattr -dr com.apple.quarantine "$APP"
    if xattr -p com.apple.quarantine "$APP/BeagleTerm" >/dev/null 2>&1; then fail "quarantine still set after xattr -dr"; fi
    echo "quarantine cleared"
fi

step "2. packaged beaglectl"
ctl="$APP/beaglectl"
v="$(limit 30 "$ctl" version)" || fail "packaged beaglectl does not run"
echo "beaglectl version: $v"
if [ -n "$EXPECT" ] && [ "$v" != "$EXPECT" ]; then fail "packaged beaglectl is $v, expected $EXPECT"; fi

step "3. start the app"
echo "dotnet: $(command -v dotnet || echo 'NOT ON PATH')"
dotnet --list-runtimes || true
if [ "$goos" = linux ]; then
    [ -n "${DISPLAY:-}" ] || fail "no DISPLAY (start Xvfb first, as the workflow does)"
fi
"$APP/BeagleTerm" > "$OUT/app.stdout.log" 2> "$OUT/app.stderr.log" &
app_pid=$!
cleanup() {
    kill "$app_pid" 2>/dev/null || true
    # The local daemon outlives the window by design (tmux model); end it so the runner is left clean.
    pkill -f '[B]eagleTerm.SessionServer.dll' 2>/dev/null || true
}
trap cleanup EXIT

sleep 5
kill -0 "$app_pid" 2>/dev/null || { cat "$OUT/app.stderr.log" >&2; fail "the app exited within 5s"; }
echo "app running (pid $app_pid)"

step "4. local session server"
reachable=""
for _ in $(seq 1 60); do
    kill -0 "$app_pid" 2>/dev/null || { cat "$OUT/app.stderr.log" >&2; fail "the app exited while its session server was starting"; }
    if limit 20 "$ctl" capabilities --json > "$OUT/capabilities.json" 2>"$OUT/capabilities.err" \
        && grep -q '"reachable": *true' "$OUT/capabilities.json"; then
        reachable=1; break
    fi
    sleep 2
done
[ -n "$reachable" ] || { shot server-unreachable; cat "$OUT/capabilities.json" "$OUT/capabilities.err" >&2 || true; fail "session server not reachable within 120s"; }
grep -o '"version": *"[^"]*"' "$OUT/capabilities.json" | head -2
sleep 5
shot started

step "5. a PowerShell command through the session server"
# A new desktop has no shell until the user starts one: typing a command into its prompt opens a
# local PowerShell session and runs the command there. Do exactly that, with real keystrokes.
type_into_window() {
    local text="$1"
    if [ "$goos" = darwin ]; then
        # Needs the Accessibility permission for the shell running this (GitHub's macOS images grant it).
        osascript \
            -e "tell application \"System Events\" to set frontmost of (first process whose unix id is $app_pid) to true" \
            -e 'delay 1' \
            -e "tell application \"System Events\" to keystroke \"$text\"" \
            -e 'tell application "System Events" to key code 36'
    else
        local win
        win="$(xdotool search --sync --onlyvisible --name 'Beagle Terminal' | head -1)"
        [ -n "$win" ] || return 1
        xdotool windowfocus --sync "$win" && sleep 1 \
            && xdotool type --delay 40 "$text" && xdotool key Return
    fi
}
type_into_window 'Get-Location' || fail "could not type into the window (no window found, or no permission to send keys)"
ok=""
for _ in $(seq 1 45); do
    # Computed, so the marker cannot come from echoing the command's own text.
    if limit 60 "$ctl" exec "'beagle-smoke-' + (20 + 22)" > "$OUT/exec.json" 2>"$OUT/exec.err" \
        && grep -q 'beagle-smoke-42' "$OUT/exec.json"; then
        ok=1; break
    fi
    sleep 2
done
[ -n "$ok" ] || { shot exec-failed; cat "$OUT/exec.json" "$OUT/exec.err" >&2 || true; fail "beaglectl exec did not run PowerShell"; }
cat "$OUT/exec.json"

shot screen

step "6. standalone beaglectl"
[ -f "$ASSETS/beaglectl-$goos-$goarch" ] || fail "no beaglectl-$goos-$goarch"
# A copy: a downloaded file (and an Actions artifact) arrives without its execute bit.
raw="$(mktemp -d)/beaglectl-$goos-$goarch"
cp "$ASSETS/beaglectl-$goos-$goarch" "$raw"
chmod +x "$raw"
rv="$(limit 30 "$raw" version)" || fail "beaglectl-$goos-$goarch does not run"
echo "beaglectl-$goos-$goarch version: $rv"
bin="$(mktemp -d)"
BEAGLECTL_BASE_URL="file://$ASSETS" BEAGLECTL_INSTALL_DIR="$bin" sh "$ASSETS/install-beaglectl.sh"
iv="$(limit 30 "$bin/beaglectl" version)" || fail "the installed beaglectl does not run"
[ "$iv" = "$rv" ] || fail "install-beaglectl.sh installed $iv, the release binary is $rv"
if [ -n "$EXPECT" ] && [ "$rv" != "$EXPECT" ]; then fail "standalone beaglectl is $rv, expected $EXPECT"; fi

echo
echo "SMOKE PASSED ($rid)"
