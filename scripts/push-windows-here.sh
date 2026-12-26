#!/usr/bin/env bash
# Stands in for ssh when push-windows.sh installs on the machine it runs on (--here): takes ssh's arguments, leaves out
# the options and the host, and runs the command in a shell here, as ssh would in a shell there. So the lock, the commit
# check, rsync and the install go one way, whichever machine is the target.
set -euo pipefail
while [ $# -gt 0 ]; do
    case "$1" in
        -o|-l) shift 2 ;;
        -*) shift ;;
        *) break ;;
    esac
done
shift   # the host
exec bash -c "$*"
