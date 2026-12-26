# Sourced by push-windows.sh: a lock HELD ON THE TARGET for one push's rsync + install.
#
#   push_lock_acquire <host> <wait-seconds>   # 0 = held; 1 = timed out or could not reach the host
#   push_lock_held                            # 0 = still held, as far as this side can tell
#   push_lock_guard                           # prints the shell line that starts every write on the target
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
# The lock and the files go over separate connections, so the one that holds the lock can end while an rsync
# goes on. Looking at the lock on this side only narrows that gap. So the target decides: every command that
# writes there, and the install that reads what was written, starts with push_lock_guard, which takes a second lock (<name>.write) for as long as that command
# lives and then checks that the owner written down is still this push. Whoever takes the main lock writes its own
# name first and then waits for the write lock once: a write that had begun is over by then, and no later one of
# the former owner passes its check.
#
# Where on the target: /mnt/wsl when the user can write there — WSL2 shares that tmpfs between every
# distro on the machine, and two distros of one machine install into the same %USERPROFILE% — else
# ~/.local/state of the distro the push logs into. BEAGLE_PUSH_LOCK_DIR in the target's environment
# overrides both (the tests use it).

PUSH_LOCK_NAME="beagle-term-push-windows"
# How the target is reached: `"${PUSH_SSH[@]}" <host> <command>`. push-windows.sh --here puts push-windows-here.sh in.
PUSH_SSH=(ssh -o BatchMode=yes)
PL_DIR=""; PL_KEEPER=""; PL_HOLDER=""; PL_WHO=""
# On the target: f = the lock file. One line, for push_lock_guard.
PL_FILE='d="${BEAGLE_PUSH_LOCK_DIR:-}"; if [ -z "$d" ]; then if [ -d /mnt/wsl ] && [ -w /mnt/wsl ]; then d=/mnt/wsl; else d="$HOME/.local/state"; fi; fi; f="$d/'"$PUSH_LOCK_NAME"'.lock"'

push_lock_acquire() {
    local host="$1" wait="${2:-1200}" owner="$$" said=0 alive deadline remote
    PL_DIR=$(mktemp -d) && mkfifo "$PL_DIR/in" || { echo "ERROR: cannot make the push lock's fifo" >&2; return 1; }
    # The random end keeps two owners apart whatever their machine's name, pid and second.
    PL_WHO="$(hostname 2>/dev/null || echo '?') pid $$ since $(date -u +%Y-%m-%dT%H:%M:%SZ) ${PL_DIR##*.}"
    remote=$(cat <<REMOTE
$PL_FILE
mkdir -p "\$d" || exit 1
exec 8>>"\$f" 9>>"\$f.write" || exit 1
if ! flock -n 8; then
    echo "PUSH_LOCK_WAIT \$(cat "\$f.owner" 2>/dev/null)"
    flock -w $wait 8 || { echo PUSH_LOCK_TIMEOUT; exit 1; }
fi
was=\$(cat "\$f.owner" 2>/dev/null)
printf '%s\n' '$PL_WHO' > "\$f.owner" || exit 1
if ! flock -n 9; then
    echo "PUSH_LOCK_WAIT \$was"
    left=\$(($wait - SECONDS)); [ "\$left" -gt 0 ] || left=0
    flock -w "\$left" 9 || { echo PUSH_LOCK_TIMEOUT; exit 1; }
fi
exec 9>&-
echo PUSH_LOCK_HELD
read -r _ || true
REMOTE
)
    # The holder: ssh reading the FIFO. It blocks opening the FIFO until the keeper opens its end.
    ( exec "${PUSH_SSH[@]}" "$host" "bash -c $(printf '%q' "$remote")" <"$PL_DIR/in" ) >"$PL_DIR/out" 2>&1 &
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

# The start of a command on the target that writes there: `ssh host "$(push_lock_guard) && ..."`, and rsync's
# --rsync-path. What follows keeps fd 9, and with it the write lock, until it ends. The wait is for this push's own
# last write to be gone, or for a new owner that is just looking.
push_lock_guard() {
    printf '%s' "$PL_FILE; exec 9>>\"\$f.write\" && flock -w 60 9 && { [ \"\$(cat \"\$f.owner\")\" = '$PL_WHO' ] || { echo 'another push has the lock now' >&2; false; }; }"
}

push_lock_release() {
    # Safe under set -e: an already-gone keeper or a holder that exited nonzero is not an error here.
    if [ -n "$PL_KEEPER" ]; then kill "$PL_KEEPER" 2>/dev/null || true; fi
    if [ -n "$PL_HOLDER" ]; then wait "$PL_HOLDER" 2>/dev/null || true; fi
    if [ -n "$PL_DIR" ]; then rm -rf "$PL_DIR"; fi
    PL_DIR=""; PL_KEEPER=""; PL_HOLDER=""; PL_WHO=""
    return 0
}
