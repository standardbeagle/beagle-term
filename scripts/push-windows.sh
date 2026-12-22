#!/usr/bin/env bash
# Build the Windows app HERE (Linux) and install + restart it on a Windows machine's desktop.
#
#   scripts/push-windows.sh <host>              # build, push to <host>, restart the app there
#   scripts/push-windows.sh --no-build <host>   # push the existing publish/win-x64
#   BEAGLE_PUSH_HOST=<host> scripts/push-windows.sh   # the host from the environment instead
#   tman push-win [--no-build] <host>
#
#   scripts/push-windows.sh --build-only        # build and verify the package; touch no machine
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
# target only: the build reads this checkout, so pushes run from one shared checkout still race on it.
# Push a given commit from a worktree of its own:
#   wt=$(mktemp -d) && git worktree add --detach "$wt" <commit> && (cd "$wt" && tman push-win <host>); git worktree remove --force "$wt"
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
# shellcheck source=push-windows-lock.sh
. "$REPO_ROOT/scripts/push-windows-lock.sh"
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
host="${BEAGLE_PUSH_HOST:-}"
for arg in "$@"; do
    case "$arg" in
        --no-build) build=0 ;;
        --build-only) push=0 ;;
        -h|--help) sed -n '2,28p' "$0"; exit 0 ;;
        -*) echo "unknown option: $arg" >&2; exit 2 ;;
        *) host="$arg" ;;
    esac
done
if [ "$push" = 1 ] && [ -z "$host" ]; then
    echo "usage: scripts/push-windows.sh [--no-build] <host> | --build-only   (or set BEAGLE_PUSH_HOST)" >&2
    exit 2
fi

pkg="$REPO_ROOT/publish/win-x64"
if [ "$build" = 1 ]; then
    # The Windows app plus the Linux payloads it deploys to WSL/SSH hosts; nothing else.
    BEAGLE_RIDS=win-x64 BEAGLE_SERVER_RIDS=linux-x64 bash "$REPO_ROOT/scripts/build.sh"
fi
[ -f "$pkg/BeagleTerm.exe" ] || { echo "ERROR: no package at $pkg (run without --no-build)" >&2; exit 1; }
if [ "$push" = 0 ]; then
    step "Built and verified $pkg; not pushed (--build-only)"
    exit 0
fi

# Runs on the WSL side. An ssh login has no WSL_INTEROP, so Windows binaries fail with "Invalid
# argument": borrow the socket of the running WSL instance (the newest one that answers).
interop='for s in $(ls -t /run/WSL/*_interop 2>/dev/null); do export WSL_INTEROP=$s; /mnt/c/Windows/System32/cmd.exe /c ver >/dev/null 2>&1 && break; done; PS=/mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe'

step "Resolving %USERPROFILE% on $host"
profile=$(ssh -o BatchMode=yes "$host" "$interop; wslpath -u \"\$(\$PS -NoProfile -Command '\$env:USERPROFILE' | tr -d '\r')\"")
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

step "Syncing $pkg -> $host:$incoming"
# Only what changed is sent. The build gives every file a time made from its content, so rsync's size-and-time
# check finds the changed files without reading the 460 MB already there (by checksum: 16s on a tablet), and
# -z compresses what does go. drvfs has no Unix owners or modes, so none are copied.
deploy_stamp_content_times "$pkg"
ssh -o BatchMode=yes "$host" "mkdir -p '$incoming' '$tools'"
rsync -rltz --delete --no-perms --no-owner --no-group --exclude '*.pdb' --info=stats1 \
    "$pkg/" "$host:$incoming/"
rsync -rt --no-perms --no-owner --no-group \
    "$REPO_ROOT/scripts/install-windows.ps1" "$REPO_ROOT/scripts/verify-package.ps1" \
    "$REPO_ROOT/scripts/push-windows-apply.ps1" "$REPO_ROOT/scripts/windows-gui-close.ps1" \
    "$REPO_ROOT/scripts/windows-appdir-processes.ps1" "$host:$tools/"

step "Installing and restarting on $host"
ssh -o BatchMode=yes "$host" "$interop; \$PS -NoProfile -ExecutionPolicy Bypass -File \"\$(wslpath -w '$tools/push-windows-apply.ps1')\" -Source \"\$(wslpath -w '$incoming')\" 2>&1 | tr -d '\r'; exit \${PIPESTATUS[0]}" |
    while IFS= read -r line; do printf '[%ss] %s\n' "$(step_elapsed)" "$line"; done
