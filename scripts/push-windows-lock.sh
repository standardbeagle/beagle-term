# Sourced by push-windows.sh: a lock HELD ON THE TARGET for one push's rsync + install.
#
#   push_lock_acquire <host> <wait-seconds>   # 0 = held; 1 = timed out or could not reach the host
#   push_lock_held                            # 0 = still held, as far as this side can tell
#   push_lock_release                         # idempotent; push-windows.sh calls it from its EXIT trap
#
# Without it two pushes to one machine both `rsync --delete` into the same .incoming folder and the
# install that follows takes a mix of two builds. A lock on the pushing machine would only see pushes
# started from that machine; the target is the one place every push passes through.
#
# The target is reached as push-windows.sh reaches it: ssh into the machine's WSL distro, so the
# remote side is a Linux shell with flock(1). A shell there takes the lock file and then blocks on
# `read` from its stdin. That stdin is the ssh's, fed from a local FIFO whose only writer is a keeper
# process that lives exactly as long as the pushing script ($$): release kills the keeper, and so does
# the script dying any way at all (a SIGKILL runs no trap — the keeper sees its owner gone within a
# second). The FIFO reaching EOF ends the remote `read`, the remote shell exits, and the kernel drops
# the flock. A dropped connection does the same from the other side. There is no lock file to go
# stale: the lock lives as long as a process, never as long as a file.
#
# The script itself never opens the FIFO, so nothing it starts (rsync, the install's ssh) inherits it.
#
# Where on the target: /mnt/wsl when the user can write there — WSL2 shares that tmpfs between every
# distro on the machine, and two distros of one machine install into the same %USERPROFILE% — else
# ~/.local/state of the distro the push logs into. BEAGLE_PUSH_LOCK_DIR in the target's environment
# overrides both (the tests use it).

PUSH_LOCK_NAME="beagle-term-push-windows"
PL_DIR=""; PL_KEEPER=""; PL_HOLDER=""

push_lock_acquire() {
    local host="$1" wait="${2:-1200}" owner="$$" said=0 alive deadline remote who
    who="$(hostname 2>/dev/null || echo '?') pid $$ since $(date -u +%Y-%m-%dT%H:%M:%SZ)"
    PL_DIR=$(mktemp -d) && mkfifo "$PL_DIR/in" || { echo "ERROR: cannot make the push lock's fifo" >&2; return 1; }
    remote=$(cat <<REMOTE
d="\${BEAGLE_PUSH_LOCK_DIR:-}"
if [ -z "\$d" ]; then
    if [ -d /mnt/wsl ] && [ -w /mnt/wsl ]; then d=/mnt/wsl; else d="\$HOME/.local/state"; fi
fi
f="\$d/$PUSH_LOCK_NAME.lock"
mkdir -p "\$d" || exit 1
exec 8>>"\$f" || exit 1
if ! flock -n 8; then
    echo "PUSH_LOCK_WAIT \$(cat "\$f.owner" 2>/dev/null)"
    flock -w $wait 8 || { echo PUSH_LOCK_TIMEOUT; exit 1; }
fi
printf '%s\n' '$who' > "\$f.owner"
echo PUSH_LOCK_HELD
read -r _ || true
REMOTE
)
    # The holder: ssh reading the FIFO. It blocks opening the FIFO until the keeper opens its end.
    ( exec ssh -o BatchMode=yes "$host" "bash -c $(printf '%q' "$remote")" <"$PL_DIR/in" ) >"$PL_DIR/out" 2>&1 &
    PL_HOLDER=$!
    # Its sleep must not hold the FIFO too, or a release would wait out the sleep.
    ( while kill -0 "$owner" 2>/dev/null; do sleep 1 >/dev/null; done ) >"$PL_DIR/in" 2>/dev/null </dev/null &
    PL_KEEPER=$!
    deadline=$((SECONDS + wait + 60))
    while :; do
        # Whether the holder is alive is sampled BEFORE its output is read: the remote prints its verdict
        # (PUSH_LOCK_TIMEOUT) and then exits, so a holder seen dead here has finished writing, and the
        # reads below see its last word. Read first and the holder can print TIMEOUT and exit between the
        # read and the liveness check, which reported a timeout as "could not take the lock" (#436).
        alive=1
        kill -0 "$PL_HOLDER" 2>/dev/null || alive=0
        grep -q PUSH_LOCK_HELD "$PL_DIR/out" 2>/dev/null && return 0
        if grep -q PUSH_LOCK_TIMEOUT "$PL_DIR/out" 2>/dev/null; then
            echo "ERROR: another push still holds $host's push lock after ${wait}s; nothing was sent" >&2
            push_lock_release; return 1
        fi
        if [ "$said" = 0 ] && grep -q PUSH_LOCK_WAIT "$PL_DIR/out" 2>/dev/null; then
            echo "==> Another push to $host is installing ($(sed -n 's/^PUSH_LOCK_WAIT *//p' "$PL_DIR/out" | head -n 1)); waiting up to ${wait}s"
            said=1
        fi
        if [ "$alive" = 0 ] || [ "$SECONDS" -ge "$deadline" ]; then
            echo "ERROR: could not take $host's push lock: $(grep -v '^[[:space:]]*$' "$PL_DIR/out" 2>/dev/null | tail -n 1)" >&2
            push_lock_release; return 1
        fi
        sleep 0.2
    done
}

# The holder is the ssh whose remote shell has the lock: when it has ended, the lock is gone.
push_lock_held() { [ -n "$PL_HOLDER" ] && kill -0 "$PL_HOLDER" 2>/dev/null; }

push_lock_release() {
    # Safe under set -e: an already-gone keeper or a holder that exited nonzero is not an error here.
    if [ -n "$PL_KEEPER" ]; then kill "$PL_KEEPER" 2>/dev/null || true; fi
    if [ -n "$PL_HOLDER" ]; then wait "$PL_HOLDER" 2>/dev/null || true; fi
    if [ -n "$PL_DIR" ]; then rm -rf "$PL_DIR"; fi
    PL_DIR=""; PL_KEEPER=""; PL_HOLDER=""
    return 0
}
