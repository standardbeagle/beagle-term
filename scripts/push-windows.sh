#!/usr/bin/env bash
# Build the Windows app HERE (Linux) and install + restart it on a Windows machine's desktop.
#
#   scripts/push-windows.sh <host>              # build, push to <host>, restart the app there
#   scripts/push-windows.sh --no-build <host>   # push the existing publish/win-x64
#   BEAGLE_PUSH_HOST=<host> scripts/push-windows.sh   # the host from the environment instead
#   scripts/push-windows.sh --here              # install on this machine, run inside its WSL (scripts/deploy.sh windows)
#   tman push-win [--no-build] <host>
#
#   scripts/push-windows.sh --build-only        # build and verify the package; touch no machine
#   scripts/push-windows.sh --allow-older <host>   # go back to an older build, or install one that is not on main
#
# <host> is the ssh alias of the machine's WSL distro, not its Windows sshd: the Windows side is
# driven through WSL interop (powershell.exe), which runs as the logged-in user IN their desktop
# session — what relaunching a GUI needs, and what a Windows sshd login (session 0) cannot do.
#
# The package is rsynced into %USERPROFILE%\.local\opt\beagle-term.incoming, so a repeat push sends
# only what changed, then the repo's own install-windows.ps1 does the install (staged, verified,
# swapped by rename, rolled back on failure). Closing the GUI loses nothing: what runs in a session
# server outlives it, a remote host's daemon included. The local daemon ON that machine is stopped
# by the install (its local terminals end). A remote daemon is left alone until the new GUI connects
# and asks to replace it — answering Replace there ends that host's running terminals.
#
# One push at a time per machine: the sync and install run under a lock held ON the machine
# (push-windows-lock.sh), so a second push waits for the first to finish installing — up to
# BEAGLE_PUSH_LOCK_WAIT seconds (1200), then fails having sent nothing — instead of both rsyncing
# --delete into the same .incoming folder and installing a mix of two builds. The lock covers the
# target only, and the target enforces it for every write (push-windows-lock.sh): the build reads this checkout, so pushes run from one shared checkout still race on it.
# Push a given commit from a worktree of its own:
#   wt=$(mktemp -d) && git worktree add --detach "$wt" <commit> && (cd "$wt" && tman push-win <host>); git worktree remove --force "$wt"
#
# A push never goes back by accident (push-windows-commit.sh): the package carries its commit, and under that lock
# the push goes on only when the installed commit is the same or an ancestor. The package must be a commit of main,
# built as committed. A commit this checkout does not know is looked for once in main as it is now; if that does not
# settle it, nothing is sent. --allow-older is for doing any of this on purpose. The install checks again, right
# before it replaces anything, that what the push compared is still what is there (install-windows.ps1
# -ExpectInstalled): the lock ends with this script, and an install it started can outlive it. For the same reason each
# push writes a random mark of its own (push-mark) into the folder last, and the mark is taken away before the folder
# changes: an install still staging from the folder then sees that its package was replaced (-ExpectSource), and
# installs no mix of two builds. The commit would not do: two builds with uncommitted changes can name the same one.
# An install that carries no commit is let through; it carries one from then on. A checkout from before this rule
# compares nothing and installs a package without a commit, so the push after it is let through as well.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
# shellcheck source=push-windows-lock.sh
. "$REPO_ROOT/scripts/push-windows-lock.sh"
# shellcheck source=push-windows-commit.sh
. "$REPO_ROOT/scripts/push-windows-commit.sh"
# shellcheck source=deploy-steps.sh
. "$REPO_ROOT/scripts/deploy-steps.sh"
# shellcheck source=deploy-cache.sh
. "$REPO_ROOT/scripts/deploy-cache.sh"
# A push reuses the frontend bundle and the session server payloads when nothing that goes into them changed
# (deploy-cache.sh). BEAGLE_BUILD_CACHE=off builds everything.
export BEAGLE_BUILD_CACHE="${BEAGLE_BUILD_CACHE:-$HOME/.cache/beagle-build}"
if [ "$BEAGLE_BUILD_CACHE" = off ]; then unset BEAGLE_BUILD_CACHE; fi
build=1
push=1
allow_older=0
here=0
host="${BEAGLE_PUSH_HOST:-}"
for arg in "$@"; do
    case "$arg" in
        --no-build) build=0 ;;
        --build-only) push=0 ;;
        --allow-older) allow_older=1 ;;
        --here) here=1 ;;
        -h|--help) sed -n '2,42p' "$0"; exit 0 ;;
        -*) echo "unknown option: $arg" >&2; exit 2 ;;
        *) host="$arg" ;;
    esac
done
if [ "$here" = 1 ]; then
    host="this-computer"
    PUSH_SSH=(bash "$REPO_ROOT/scripts/push-windows-here.sh")
    export RSYNC_RSH="bash '$REPO_ROOT/scripts/push-windows-here.sh'"
fi
if [ "$push" = 1 ] && [ -z "$host" ]; then
    echo "usage: scripts/push-windows.sh [--no-build] [--allow-older] <host>|--here | --build-only   (or set BEAGLE_PUSH_HOST)" >&2
    exit 2
fi

pkg="$REPO_ROOT/publish/win-x64"
if [ "$build" = 1 ]; then
    # Shown in the window, and a development build is never offered a public release as an update (BuildInfo.Channel).
    export BEAGLE_BUILD_CHANNEL=development
    # The Windows app plus the Linux payloads it deploys to WSL/SSH hosts; nothing else.
    BEAGLE_BUILD_FRONTEND_FIRST="${BEAGLE_BUILD_FRONTEND_FIRST:-1}" BEAGLE_RIDS=win-x64 BEAGLE_SERVER_RIDS=linux-x64 bash "$REPO_ROOT/scripts/build.sh"
fi
[ -f "$pkg/BeagleTerm.exe" ] || { echo "ERROR: no package at $pkg (run without --no-build)" >&2; exit 1; }
if [ "$push" = 0 ]; then
    step "Built and verified $pkg; not pushed (--build-only)"
    exit 0
fi

# refuse_unless_allowed <why>: ends the push, unless --allow-older was given.
refuse_unless_allowed() {
    if [ "$allow_older" = 1 ]; then echo "==> $1; going on (--allow-older)"; return 0; fi
    echo "ERROR: $1; nothing was sent. To install it anyway: --allow-older" >&2
    exit 1
}
if ! push_commit_package "$pkg"; then
    echo "ERROR: the package at $pkg does not name its commit ($PUSH_COMMIT_FILE); build it again from a git checkout" >&2
    exit 1
fi
if ! push_commit_on_main; then
    if [ "$PC_CHANGED" = 1 ]; then refuse_unless_allowed "the package was built from ${PC_COMMIT:0:9} with changes that are not committed"
    else refuse_unless_allowed "the package's commit ${PC_COMMIT:0:9} is not known to be on main"; fi
fi

# Runs on the WSL side. An ssh login has no WSL_INTEROP, so Windows binaries fail with "Invalid
# argument": borrow a socket of the running WSL instance. The distro's own init comes first, then the newest that
# answers: a program started through the socket of one wsl.exe ends with that wsl.exe, and closing the window ends the
# ones it started.
# BEAGLE_PUSH_POWERSHELL in the target's environment stands in for powershell.exe (the tests use it).
interop='for s in /run/WSL/1_interop $(ls -t /run/WSL/*_interop 2>/dev/null); do export WSL_INTEROP=$s; /mnt/c/Windows/System32/cmd.exe /c ver >/dev/null 2>&1 && break; done; PS=${BEAGLE_PUSH_POWERSHELL:-/mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe}'

step "Resolving %USERPROFILE% on $host"
profile=$("${PUSH_SSH[@]}" "$host" "$interop; wslpath -u \"\$(\$PS -NoProfile -Command '\$env:USERPROFILE' | tr -d '\r')\"")
# Must be a drvfs path. When interop or the C: mount is broken (seen after the machine slept:
# `mount -t drvfs` fails with "Bad address"), PS is missing, the profile is empty and `wslpath -u ""`
# answers ".", and the push used to carry on and rsync 400 MB into the distro's own home.
case "$profile" in
    /mnt/*) ;;
    *) echo "ERROR: could not reach Windows on $host through WSL interop (got '${profile}');" \
            "check /mnt/c is mounted in the distro — 'wsl --shutdown' on the machine usually fixes it" >&2
       exit 1 ;;
esac
incoming="$profile/.local/opt/beagle-term.incoming"
tools="$profile/.local/opt/beagle-term.push-tools"

# Held from the first write into .incoming to the end of the install; released on success, failure,
# Ctrl-C, and (by the lock's own design) a kill that runs no trap.
trap push_lock_release EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
push_lock_acquire "$host" "${BEAGLE_PUSH_LOCK_WAIT:-1200}" || exit 1

# Only now, under the lock: before it, another push could still install something newer.
if ! push_commit_installed "$host" "$profile"; then
    echo "ERROR: could not read which build is installed on $host; nothing was sent" >&2
    exit 1
fi
if ! push_commit_follows; then
    if [ "$PC_INSTALLED" = unreadable ]; then refuse_unless_allowed "the installed build's $PUSH_COMMIT_FILE on $host cannot be read"
    elif ! pc_known "$PC_INSTALLED"; then refuse_unless_allowed "$host runs commit ${PC_INSTALLED:0:9}, which neither this checkout nor main knows"
    elif pc_ancestor "$PC_COMMIT" "$PC_INSTALLED"; then refuse_unless_allowed "$host runs ${PC_INSTALLED:0:9}, which is newer than this package (${PC_COMMIT:0:9})"
    else refuse_unless_allowed "$host runs ${PC_INSTALLED:0:9}, which this package (${PC_COMMIT:0:9}) does not contain"; fi
fi
case "$PC_INSTALLED" in none|unmarked|unreadable) was="$PC_INSTALLED" ;; *) was="${PC_INSTALLED:0:9}" ;; esac
step "Installed on $host: $was; pushing ${PC_COMMIT:0:9}"

step "Syncing $pkg -> $host:$incoming"
# Only what changed is sent. The build gives every file a time made from its content, so rsync's size-and-time
# check finds the changed files without reading the 460 MB already there (by checksum: 16s on a tablet), and
# -z compresses what does go. drvfs has no Unix owners or modes, so none are copied.
deploy_stamp_content_times "$pkg"
# Each write is let through on the target only while this push has its lock, and the next push waits for one that has
# begun (push_lock_guard): this push's own look at the lock, below, is too late for what an rsync does meanwhile.
guard="$(push_lock_guard)"
PUSH_MARK_FILE="push-mark"
push_mark="$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')"
[[ "$push_mark" =~ ^[0-9a-f]{32}$ ]] || { echo "ERROR: could not make this push's mark; nothing was sent" >&2; exit 1; }
# sent <command...>: one write; when it fails because the lock is gone, says that instead of rsync's protocol error.
lost_lock() { echo "ERROR: lost $host's push lock during the sync; nothing was installed. Push again" >&2; exit 1; }
sent() { local rc=0; "$@" || rc=$?; [ "$rc" = 0 ] || { push_lock_held || lost_lock; exit "$rc"; }; }
sent "${PUSH_SSH[@]}" "$host" "$guard && mkdir -p '$incoming' '$tools' && rm -f '$incoming/$PUSH_MARK_FILE' '$incoming/$PUSH_COMMIT_FILE'"
sent rsync --rsync-path="$guard && rsync" -rltz --delete --no-perms --no-owner --no-group --exclude '*.pdb' --exclude "/$PUSH_COMMIT_FILE" --exclude "/$PUSH_MARK_FILE" --info=stats1 \
    "$pkg/" "$host:$incoming/"
sent rsync --rsync-path="$guard && rsync" -rt --no-perms --no-owner --no-group \
    "$REPO_ROOT/scripts/install-windows.ps1" "$REPO_ROOT/scripts/verify-package.ps1" \
    "$REPO_ROOT/scripts/push-windows-apply.ps1" "$REPO_ROOT/scripts/windows-gui-close.ps1" \
    "$REPO_ROOT/scripts/windows-appdir-processes.ps1" "$host:$tools/"

sent rsync --rsync-path="$guard && rsync" -t --no-perms --no-owner --no-group "$pkg/$PUSH_COMMIT_FILE" "$host:$incoming/"
# Last of all: the mark says that everything before it is this push's. A new file (the old one was removed above), so an
# install that hard-linked the old one keeps what it staged.
sent "${PUSH_SSH[@]}" "$host" "$guard && printf '%s\n' $push_mark > '$incoming/$PUSH_MARK_FILE'"

# Without the lock another push may have the folder by now. The install starts with the guard too: it takes the files
# from the folder, so a push that has the lock next waits until it is done.
push_lock_held || lost_lock
step "Installing and restarting on $host"
"${PUSH_SSH[@]}" "$host" "$guard || exit 1; $interop; \$PS -NoProfile -ExecutionPolicy Bypass -File \"\$(wslpath -w '$tools/push-windows-apply.ps1')\" -Source \"\$(wslpath -w '$incoming')\" -ExpectInstalled $PC_INSTALLED -ExpectSource $push_mark 2>&1 | tr -d '\r'; exit \${PIPESTATUS[0]}" |
    while IFS= read -r line; do printf '[%ss] %s\n' "$(step_elapsed)" "$line"; done
