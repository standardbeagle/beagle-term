#!/usr/bin/env bash
# Install a Linux or macOS release the way the install guide tells users to, then prove it works.
#
#   scripts/installer-smoke.sh <assets-dir> [<expected-version>]
#
# <assets-dir> holds the release assets: BeagleTerm-<rid>.tar.gz, bctl-<os>-<arch>,
# install.sh, install-bctl.sh and SHA256SUMS (a published release's, or a release dry run's artifacts).
# The app is installed with install.sh, the README's one-liner. A self-contained archive needs no .NET
# (SMOKE_NO_DOTNET=1 fails the run if one is on PATH, so a pass proves it); a framework-dependent one
# gets the runtime from install.sh itself. Linux still needs WebKitGTK 4.1 and a display, which
# .github/workflows/installer-smoke.yml installs with the guide's own command.
#
# Linux also needs xdotool (and ImageMagick's `import` for screenshots) to drive the window.
#
# Checks, each a failure if it does not hold:
#   1. the archive matches SHA256SUMS; install.sh (run twice: install, then upgrade) puts it in
#      ~/.local/opt/BeagleTerm with its launcher, bctl link (and beaglectl, its old name) and menu entry
#   2. the packaged bctl runs (`bctl version`), and so does the beaglectl shim beside it
#   3. the app starts and stays up
#   4. its local session server comes up (`bctl capabilities --json`: daemon reachable)
#   5. a PowerShell command runs through it: typed into the window's prompt as a user would, which
#      opens a local PowerShell session, then `bctl exec` (-> the window -> the session server)
#   6. the standalone bctl installs with install-bctl.sh and runs, and the host's raw
#      bctl-<os>-<arch> runs
#
# SMOKE_QUARANTINE=1 (macOS) also records, on a scratch copy marked as a browser download, what
# Gatekeeper does with the unsigned archive (evidence in gatekeeper.txt; install.sh clears the flag).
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
export BEAGLE_SCREENS_DIR="$OUT/screens"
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
    # Evidence for the guide and for signing work, on a scratch copy: what Gatekeeper does with the archive as a
    # browser download arrives (Safari/Chrome write this flag, and bsdtar carries it onto what it unpacks).
    step "1a. Gatekeeper on a quarantined, unsigned download (scratch copy)"
    qdir="$(mktemp -d)"
    cp "$archive" "$qdir/q.tar.gz"
    xattr -w com.apple.quarantine "0083;$(printf '%x' "$(date +%s)");Safari;$(uuidgen)" "$qdir/q.tar.gz"
    tar xzf "$qdir/q.tar.gz" -C "$qdir"
    {
        echo "spctl --status: $(spctl --status 2>&1 || true)"
        echo "quarantine on BeagleTerm after unpacking: $(xattr -p com.apple.quarantine "$qdir/BeagleTerm/BeagleTerm" 2>&1 || echo none)"
        echo "spctl --assess BeagleTerm: $(spctl --assess --type execute -vv "$qdir/BeagleTerm/BeagleTerm" 2>&1 || true)"
        echo "codesign -dv BeagleTerm: $(codesign -dv "$qdir/BeagleTerm/BeagleTerm" 2>&1 | tr '\n' ' ' || true)"
        if limit 20 "$qdir/BeagleTerm/bctl" version >/dev/null 2>&1; then
            echo "quarantined bctl: ran"
        else
            echo "quarantined bctl: BLOCKED (exit $?)"
        fi
    } 2>&1 | tee "$OUT/gatekeeper.txt"
    rm -rf "$qdir"
fi

# The one-line installer, as the README's Quick start runs it (assets from this directory instead of GitHub).
# Twice: the second run is an upgrade over an existing install and must leave a working one.
step "1b. install.sh (the one-liner) into $APP"
[ -f "$ASSETS/install.sh" ] || fail "no install.sh among the assets"
for pass in 1 2; do
    BEAGLETERM_BASE_URL="file://$ASSETS" sh "$ASSETS/install.sh" --no-launch > "$OUT/install-$pass.log" 2>&1 \
        || { cat "$OUT/install-$pass.log" >&2; fail "install.sh run $pass failed"; }
done
cat "$OUT/install-2.log"
[ -x "$APP/BeagleTerm" ] || fail "$APP/BeagleTerm missing or not executable after install.sh"
[ -x "$HOME/.local/bin/beagleterm" ] || fail "install.sh wrote no ~/.local/bin/beagleterm launcher"
[ -L "$HOME/.local/bin/bctl" ] || fail "install.sh linked no ~/.local/bin/bctl"
[ -L "$HOME/.local/bin/beaglectl" ] || fail "install.sh linked no ~/.local/bin/beaglectl (bctl's old name)"
if [ "$goos" = linux ]; then
    [ -f "$HOME/.local/share/applications/beagleterm.desktop" ] || fail "install.sh wrote no .desktop entry"
else
    [ -x "$HOME/Applications/BeagleTerm.app/Contents/MacOS/BeagleTerm" ] || fail "install.sh wrote no ~/Applications/BeagleTerm.app"
    if xattr -p com.apple.quarantine "$APP/BeagleTerm" >/dev/null 2>&1; then fail "quarantine still set after install.sh"; fi
    # A Developer ID build (docs/release/signing.md) must be signed through and through, and accepted by
    # Gatekeeper; an ad-hoc one (no secrets) is recorded as such and not judged.
    if codesign -dv "$APP/BeagleTerm" 2>&1 | grep -q 'Authority=Developer ID Application'; then
        step "1c. Developer ID signature and notarization"
        bad=0
        while IFS= read -r -d '' f; do
            if file -b "$f" | grep -q 'Mach-O'; then
                codesign --verify --deep --strict "$f" 2>/dev/null || { echo "  not validly signed: ${f#"$APP"/}"; bad=1; }
                codesign -dv "$f" 2>&1 | grep -q 'Authority=Developer ID Application' || { echo "  not Developer ID signed: ${f#"$APP"/}"; bad=1; }
            fi
        done < <(find "$APP" -type f -print0)
        [ "$bad" = 0 ] || fail "a signed build has unsigned or invalid Mach-O files"
        spctl --assess --type execute -vv "$APP/BeagleTerm" 2>&1 | tee "$OUT/spctl.txt"
        grep -q 'source=Notarized Developer ID' "$OUT/spctl.txt" || fail "Gatekeeper does not see BeagleTerm as notarized"
        # stapler works on bundles, disk images and installer packages only; the archive is a directory of
        # binaries, so its ticket is checked online by spctl above instead.
        echo "Developer ID signed and notarized"
    else
        echo "macOS signature: ad-hoc (an unsigned build; see docs/release/signing.md)"
    fi
fi
if [ -f "$APP/libcoreclr.so" ] || [ -f "$APP/libcoreclr.dylib" ]; then
    echo "self-contained archive: no .NET needed"
    if [ "${SMOKE_NO_DOTNET:-}" = 1 ] && command -v dotnet >/dev/null 2>&1; then fail "SMOKE_NO_DOTNET set but dotnet is on PATH: the test would not prove the archive needs none"; fi
fi

step "2. packaged bctl"
ctl="$APP/bctl"
v="$(limit 30 "$ctl" version)" || fail "packaged bctl does not run"
echo "bctl version: $v"
if [ -n "$EXPECT" ] && [ "$v" != "$EXPECT" ]; then fail "packaged bctl is $v, expected $EXPECT"; fi
sv="$(limit 30 "$HOME/.local/bin/beaglectl" version 2>/dev/null)" || fail "the beaglectl shim does not run"
[ "$sv" = "$v" ] || fail "the beaglectl shim printed $sv, bctl is $v"

step "3. start the app"
echo "dotnet: $(command -v dotnet || echo 'NOT ON PATH')"
command -v dotnet >/dev/null 2>&1 && dotnet --list-runtimes || true
if [ "$goos" = linux ]; then
    [ -n "${DISPLAY:-}" ] || fail "no DISPLAY (start Xvfb first, as the workflow does)"
fi
# Through the installer's launcher, as the menu entry and `beagleterm` start it.
"$HOME/.local/bin/beagleterm" > "$OUT/app.stdout.log" 2> "$OUT/app.stderr.log" &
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
[ -n "$ok" ] || { shot exec-failed; cat "$OUT/exec.json" "$OUT/exec.err" >&2 || true; fail "bctl exec did not run PowerShell"; }
cat "$OUT/exec.json"

shot screen

step "5b. Codex and opencode ask a question as a card, with nothing set up"
if [ -d "$APP/agent-shim" ] && [ "$goos" = linux ]; then
    limit 600 node "$(dirname "$0")/agent-first-question.mjs" "$ctl" "$OUT/agents" || { shot agent-question; fail "an agent in a fresh account could not ask a question as a card"; }
    shot agent-question
fi

step "6. standalone bctl"
[ -f "$ASSETS/bctl-$goos-$goarch" ] || fail "no bctl-$goos-$goarch"
# A copy: a downloaded file (and an Actions artifact) arrives without its execute bit.
raw="$(mktemp -d)/bctl-$goos-$goarch"
cp "$ASSETS/bctl-$goos-$goarch" "$raw"
chmod +x "$raw"
rv="$(limit 30 "$raw" version)" || fail "bctl-$goos-$goarch does not run"
echo "bctl-$goos-$goarch version: $rv"
bin="$(mktemp -d)"
BCTL_BASE_URL="file://$ASSETS" BCTL_INSTALL_DIR="$bin" sh "$ASSETS/install-bctl.sh"
iv="$(limit 30 "$bin/bctl" version)" || fail "the installed bctl does not run"
[ "$iv" = "$rv" ] || fail "install-bctl.sh installed $iv, the release binary is $rv"
if [ -n "$EXPECT" ] && [ "$rv" != "$EXPECT" ]; then fail "standalone bctl is $rv, expected $EXPECT"; fi

echo
echo "SMOKE PASSED ($rid)"
