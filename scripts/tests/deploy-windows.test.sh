#!/usr/bin/env bash
# Tests of scripts/deploy.sh windows, the push from inside the target machine's own WSL, with no Windows machine: a fake
# wslpath names a temp directory as %USERPROFILE%, a fake powershell.exe installs by copying, and ssh fails if anything
# calls it. The lock, the commit check, rsync and git are real.
#
#   bash scripts/tests/deploy-windows.test.sh
#
# What it proves: it waits while another push holds the machine's lock, and changes nothing until then; it refuses an
# older build and one with uncommitted changes, unless --allow-older is given; and a copy that fails leaves the install.
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
work="$(mktemp -d)"
pids=()
cleanup() {
    local p
    for p in ${pids[@]+"${pids[@]}"}; do kill "$p" 2>/dev/null || true; done
    rm -rf "$work"
}
trap cleanup EXIT

out="$work/out"
fail() { echo "FAIL: $*" >&2; sed 's/^/  output: /' "$out" >&2 2>/dev/null || true; exit 1; }
ok() { echo "ok - $* (${SECONDS}s)"; }

export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_SYSTEM=/dev/null
export GIT_AUTHOR_NAME=t GIT_AUTHOR_EMAIL=t@example.invalid GIT_COMMITTER_NAME=t GIT_COMMITTER_EMAIL=t@example.invalid
repo="$work/repo"
git init -q -b main "$repo"
git -C "$repo" commit -q --allow-empty -m old; old=$(git -C "$repo" rev-parse HEAD)
git -C "$repo" commit -q --allow-empty -m new; new=$(git -C "$repo" rev-parse HEAD)
git -C "$repo" update-ref refs/remotes/origin/main HEAD
mkdir -p "$repo/scripts" "$repo/publish/win-x64/wwwroot" "$work/bin" "$work/home" "$work/profile"
cp "$here/../"*.sh "$here/../"*.ps1 "$repo/scripts/"

# push-windows.sh wants a path under /mnt.
export FAKE_PROFILE="/mnt/..$work/profile" HOME="$work/home" LOG="$work/log"
export BEAGLE_PUSH_LOCK_DIR="$work/lock" BEAGLE_PUSH_POWERSHELL="$work/bin/powershell" BEAGLE_PUSH_MAIN_URL="$work/nowhere"
app="$work/profile/.local/opt/beagle-term"
incoming="$app.incoming"
cat > "$work/bin/ssh" <<'FAKE'
#!/usr/bin/env bash
echo ssh >> "$LOG"
exit 255
FAKE
cat > "$work/bin/wslpath" <<'FAKE'
#!/usr/bin/env bash
if [ "$1" = -u ]; then echo "$FAKE_PROFILE"; else echo "$2"; fi
FAKE
cat > "$work/bin/powershell" <<'FAKE'
#!/usr/bin/env bash
source=""
while [ $# -gt 0 ]; do
    case "$1" in
        -Command) echo 'C:\fake'; exit 0 ;;
        -Source) source="$2"; shift ;;
    esac
    shift
done
echo install >> "$LOG"
rm -rf "$FAKE_PROFILE/.local/opt/beagle-term"
cp -r "$source" "$FAKE_PROFILE/.local/opt/beagle-term"
FAKE
chmod +x "$work/bin/"*
export PATH="$work/bin:$PATH"

# package <commit line>: publish/win-x64 is a build of it.
package() {
    printf '%s\n' "$1" > "$repo/publish/win-x64/build-commit"
    echo "app of $1" > "$repo/publish/win-x64/BeagleTerm.exe"
    echo "page of $1" > "$repo/publish/win-x64/wwwroot/index.html"
    : > "$LOG"
}
deploy() { bash "$repo/scripts/deploy.sh" windows "$@" > "$out" 2>&1; }
# The real install leaves the push's mark out; the fake one copies the whole folder.
installed_is_package() { diff -r --exclude=push-mark "$repo/publish/win-x64" "$app" || fail "$1: the package is not what is installed"; }
# unchanged <what>: the install is the one `before` was copied from, and no install was started.
unchanged() {
    diff -r "$work/before" "$app" || fail "$1: the install changed"
    ! grep -q install "$LOG" || fail "$1: an install was started"
}
remember() { rm -rf "$work/before"; cp -r "$app" "$work/before"; }

# --- a first install ---------------------------------------------------------------------------------------
package "$old"
deploy || fail "a first install failed"
installed_is_package "a first install"
remember
ok "deploy.sh windows installs through push-windows.sh"

# --- another push has the lock -----------------------------------------------------------------------------
package "$new"
rm -rf "$incoming"
bash -c 'set -euo pipefail; . "$1/push-windows-lock.sh"; PUSH_SSH=(bash "$1/push-windows-here.sh")
         push_lock_acquire this-computer 30; echo held > "$2"; while [ ! -e "$2.release" ]; do sleep 0.1; done; push_lock_release' \
    _ "$repo/scripts" "$work/holder" & holder=$!; pids+=("$holder")
for _ in $(seq 100); do [ -e "$work/holder" ] && break; sleep 0.1; done
[ -e "$work/holder" ] || fail "the other push never took the lock"
deploy & d=$!; pids+=("$d")
for _ in $(seq 100); do grep -q "Another push" "$out" 2>/dev/null && break; sleep 0.1; done
grep -q "Another push" "$out" || fail "does not say that it waits"
sleep 1
kill -0 "$d" 2>/dev/null || fail "did not wait for the lock"
unchanged "while another push holds the lock"
[ ! -e "$incoming" ] || fail "something was sent while another push holds the lock"
touch "$work/holder.release"
wait "$holder" || fail "the other push failed"
wait "$d" || fail "failed after the lock was released"
installed_is_package "after the lock was released"
remember
ok "it waits for a push that holds the lock, and changes nothing until then"

# --- older, or not committed ---------------------------------------------------------------------------------
package "$old"
if deploy; then fail "an older build went through"; fi
grep -q "is newer than this package" "$out" || fail "does not say that the installed build is newer"
unchanged "an older build"
deploy --allow-older || fail "--allow-older was refused"
installed_is_package "--allow-older"
remember
package "$new changed"
if deploy; then fail "a build with uncommitted changes went through"; fi
grep -q "changes that are not committed" "$out" || fail "does not say that the build has uncommitted changes"
unchanged "a build with uncommitted changes"
deploy --allow-older || fail "--allow-older for a changed build was refused"
installed_is_package "--allow-older for a changed build"
remember
ok "an older build and one with uncommitted changes need --allow-older"

# --- the copy fails ------------------------------------------------------------------------------------------
package "$new"
real_rsync="$(command -v rsync)" || fail "rsync is not installed"
export real_rsync
cat > "$work/bin/rsync" <<'FAKE'
#!/usr/bin/env bash
if [ "$1" = --server ]; then exit 11; fi
exec "$real_rsync" "$@"
FAKE
chmod +x "$work/bin/rsync"
if deploy; then fail "reported success although the copy failed"; fi
unchanged "a copy that failed"
rm "$work/bin/rsync"
deploy || fail "the deploy after a failed one failed"
installed_is_package "the deploy after a failed one"
! grep -q ssh "$LOG" || fail "ssh was called"
ok "a copy that fails leaves the install as it was, and the next deploy goes through"

echo "all deploy.sh windows tests passed"
