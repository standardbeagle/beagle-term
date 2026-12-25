#!/usr/bin/env bash
# Tests for the target-held push lock of scripts/push-windows.sh (scripts/push-windows-lock.sh) with no
# network and no Windows machine: a fake `ssh` on PATH runs the remote side in a local bash (HOME and
# the lock directory under a temp dir), and a fake `rsync` and install only record when they ran.
#
#   bash scripts/tests/push-windows-lock.test.sh
#
# What it proves: two pushes to one host never interleave their sync and install (the second waits,
# says so, then goes); a push that fails or is interrupted releases the lock; a holder killed with
# SIGKILL — no trap runs — releases it too; a bounded wait gives up with a clear error; and a push that lost
# the lock while it synced installs nothing.
set -euo pipefail
set -m   # each background job its own process group, so a "Ctrl-C" can be sent to one push's group

here="$(cd "$(dirname "$0")" && pwd)"
work="$(mktemp -d)"
pids=()
cleanup() {
    local p
    for p in "${pids[@]}"; do kill -KILL -- "-$p" 2>/dev/null || kill -KILL "$p" 2>/dev/null || true; done
    rm -rf "$work"
}
trap cleanup EXIT

fail() { echo "FAIL: $*" >&2; [ -f "$LOG" ] && sed 's/^/  log: /' "$LOG" >&2; exit 1; }
ok() { echo "ok - $* (${SECONDS}s)"; }
# wait_for <file> <pattern> <seconds>
wait_for() {
    local i
    for ((i = 0; i < $3 * 10; i++)); do grep -q -- "$2" "$1" 2>/dev/null && return 0; sleep 0.1; done
    return 1
}

# A repo tree holding just what push-windows.sh needs with --no-build.
repo="$work/repo"
mkdir -p "$repo/scripts" "$repo/publish/win-x64" "$work/bin" "$work/home"
cp "$here/../push-windows.sh" "$here/../push-windows-lock.sh" "$here/../push-windows-commit.sh" "$here/../deploy-steps.sh" "$here/../deploy-cache.sh" "$repo/scripts/"
: > "$repo/publish/win-x64/BeagleTerm.exe"
# The package names a commit of main and nothing is installed, so what is compared there (push-windows-commit.test.sh)
# never stops a push here.
git init -q -b main "$repo"
git -C "$repo" -c user.name=t -c user.email=t@example.invalid commit -q --allow-empty -m main
git -C "$repo" update-ref refs/remotes/origin/main HEAD
git -C "$repo" rev-parse HEAD > "$repo/publish/win-x64/build-commit"
mkdir -p "$work/home/profile"

export LOG="$work/log" FAKE_HOME="$work/home"
cat > "$work/bin/ssh" <<'FAKE'
#!/usr/bin/env bash
while [ $# -gt 0 ]; do case "$1" in -o) shift 2 ;; -*) shift ;; *) break ;; esac; done
shift   # the host
cmd="${*//\/mnt\/fake-profile/$FAKE_HOME/profile}"
case "$cmd" in
    *USERPROFILE*) echo /mnt/fake-profile ;;
    "mkdir -p "*) : ;;
    *push-windows-apply.ps1*)
        echo "install-start ${PUSH_TAG:-?}" >> "$LOG"
        sleep "${FAKE_INSTALL_SECS:-1}"
        echo "install-end ${PUSH_TAG:-?}" >> "$LOG"
        exit "${FAKE_INSTALL_EXIT:-0}" ;;
    *) HOME="$FAKE_HOME" BEAGLE_PUSH_LOCK_DIR="$FAKE_HOME/lock" exec bash -c "$cmd" ;;
esac
FAKE
cat > "$work/bin/rsync" <<'FAKE'
#!/usr/bin/env bash
echo "rsync-start ${PUSH_TAG:-?}" >> "$LOG"
sleep "${FAKE_RSYNC_SECS:-0.5}"
# The connection that holds the lock is the push's own child, like this one.
if [ -n "${FAKE_LOSE_LOCK:-}" ]; then kill $(pgrep -P "$PPID" -f beagle-term-push-windows); sleep 0.5; fi
echo "rsync-end ${PUSH_TAG:-?}" >> "$LOG"
FAKE
chmod +x "$work/bin/ssh" "$work/bin/rsync"
export PATH="$work/bin:$PATH"

push() { bash "$repo/scripts/push-windows.sh" --no-build fakehost; }
push_bg() { exec bash "$repo/scripts/push-windows.sh" --no-build fakehost; }   # with &: $! is the push itself

# Tags of the log, with runs collapsed: "A B" when A's whole push ran before B's.
runs() { awk '{print $2}' "$LOG" | uniq | tr '\n' ' ' | sed 's/ $//'; }

# --- 1. two concurrent pushes: the second waits for the first's install, says so, then goes -----------
: > "$LOG"
PUSH_TAG=A FAKE_INSTALL_SECS=3 push_bg > "$work/a.out" 2>&1 & a=$!; pids+=("$a")
wait_for "$LOG" "rsync-start A" 10 || fail "push A never started syncing"
PUSH_TAG=B push_bg > "$work/b.out" 2>&1 & b=$!; pids+=("$b")
wait "$a" || fail "push A failed: $(cat "$work/a.out")"
wait "$b" || fail "push B failed: $(cat "$work/b.out")"
[ "$(runs)" = "A B" ] || fail "the pushes interleaved: $(runs)"
grep -q "Another push to fakehost is installing" "$work/b.out" || fail "push B did not say it was waiting: $(cat "$work/b.out")"
grep -q "pid $a" "$work/b.out" || fail "push B did not name the holder: $(cat "$work/b.out")"
ok "a second push waits for the first to finish installing, and says who holds the lock"

# --- 2. a push whose install fails releases the lock ---------------------------------------------------
: > "$LOG"
if PUSH_TAG=A FAKE_INSTALL_EXIT=1 push > "$work/a.out" 2>&1; then fail "a failing install reported success"; fi
PUSH_TAG=B push > "$work/b.out" 2>&1 || fail "push after a failed one failed: $(cat "$work/b.out")"
! grep -q "Another push" "$work/b.out" || fail "a failed push left the lock held"
ok "a failed push releases the lock"

# --- 3. Ctrl-C (SIGINT to the push's process group) mid-install releases the lock ----------------------
: > "$LOG"
PUSH_TAG=A FAKE_INSTALL_SECS=60 push_bg > "$work/a.out" 2>&1 & a=$!; pids+=("$a")
wait_for "$LOG" "install-start A" 10 || fail "push A never reached the install"
kill -INT -- "-$a"
wait "$a" 2>/dev/null && fail "an interrupted push reported success"
start=$SECONDS
PUSH_TAG=B push > "$work/b.out" 2>&1 || fail "push after Ctrl-C failed: $(cat "$work/b.out")"
[ $((SECONDS - start)) -lt 10 ] || fail "push after Ctrl-C waited $((SECONDS - start))s for the lock"
ok "an interrupted push releases the lock"

# --- 4. a holder killed with SIGKILL (no trap runs) releases the lock ----------------------------------
holder() {   # holder <tag> <wait>: take the lock, say so, then hold it until killed or released by file
    exec bash -c '. "$1"; push_lock_acquire fakehost "$3" || exit 1; echo "held $2" >> "$LOG"
             while [ ! -e "$LOG.release-$2" ]; do sleep 0.2; done; push_lock_release' _ \
        "$repo/scripts/push-windows-lock.sh" "$1" "$2"
}
: > "$LOG"
holder A 30 > "$work/a.out" 2>&1 & a=$!; pids+=("$a")
wait_for "$LOG" "held A" 10 || fail "holder A never took the lock: $(cat "$work/a.out")"
holder B 30 > "$work/b.out" 2>&1 & b=$!; pids+=("$b")
wait_for "$work/b.out" "Another push" 10 || fail "holder B did not wait: $(cat "$work/b.out")"
grep -q "held B" "$LOG" && fail "holder B took a lock A still held"
kill -KILL "$a"   # the holding script only: its ssh and keeper are left to notice
{ wait "$a"; } 2>/dev/null || true
wait_for "$LOG" "held B" 10 || fail "the lock of a SIGKILLed holder was never released"
touch "$LOG.release-B"; wait "$b" || fail "holder B failed"
ok "a holder killed with SIGKILL releases the lock"

# --- 5. a bounded wait gives up clearly, having taken nothing ------------------------------------------
: > "$LOG"
holder A 30 > "$work/a.out" 2>&1 & a=$!; pids+=("$a")
wait_for "$LOG" "held A" 10 || fail "holder A never took the lock"
if ( holder B 2 ) > "$work/b.out" 2>&1; then fail "holder B took the lock A holds"; fi
grep -q "another push still holds fakehost's push lock after 2s" "$work/b.out" || fail "no clear timeout error: $(cat "$work/b.out")"
touch "$LOG.release-A"; wait "$a" || fail "holder A failed"
ok "a bounded wait times out with a clear error"

# --- 6. the lock is lost while the package is sent: another push may have it, so nothing is installed ------
: > "$LOG"
if PUSH_TAG=A FAKE_LOSE_LOCK=1 push > "$work/a.out" 2>&1; then fail "a push that lost its lock installed"; fi
grep -q "lost fakehost's push lock" "$work/a.out" || fail "no clear error for a lost lock: $(cat "$work/a.out")"
! grep -q install-start "$LOG" || fail "a push that lost its lock reached the install"
ok "a push that lost its lock during the sync installs nothing"

echo "all push-windows lock tests passed"
