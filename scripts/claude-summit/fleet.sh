#!/usr/bin/env bash
# From the hub: prepare and run on whichever fleet runner has room, then copy the evidence back.
#   fleet.sh [run.sh flags]      e.g. fleet.sh --tasks 1,2 --side panel
#   FLEET_HOST=<runner> fleet.sh ...   where only that runner has the agent's sign-in
#   FLEET_NEED=<tag> fleet.sh ...      where the machines with that tag have it: the fleet still chooses among them
# The evidence goes to $SUMMIT_PULL_TO (default ~/.cache/agent-work/claude-summit/<name>).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
name="${FLEET_NAME:-claude-summit}"
to="${SUMMIT_PULL_TO:-$HOME/.cache/agent-work/claude-summit/$name}"
log="$(mktemp)"; trap 'rm -f "$log"' EXIT
args=""; for a in "$@"; do args+=" $(printf '%q' "$a")"; done
prepare="scripts/claude-summit/run.sh --prepare$args && "
case " $* " in *" --side terminal "*) prepare="";; esac   # the terminal needs no app
status=0
fleet-run --dirty --name "$name" --kind e2e ${FLEET_HOST:+--host "$FLEET_HOST"} ${FLEET_NEED:+--need "$FLEET_NEED"} ${FLEET_CORES:+--cores "$FLEET_CORES"} ${FLEET_MEM:+--mem "$FLEET_MEM"} -- \
  "${prepare}SUMMIT_TURNS=${SUMMIT_TURNS:-25} SUMMIT_COMMIT=$(git -C "$here" merge-base HEAD origin/main | cut -c1-9) scripts/claude-summit/run.sh$args; s=\$?; echo SUMMIT dir=\$PWD/scripts/claude-summit/out; exit \$s" 2>&1 | tee "$log" || status=$?
host="$(sed -nE 's/^fleet-run: [^ ]+ on ([^:]+): exit.*/\1/p' "$log" | tail -1)"
dir="$(sed -nE 's/^.*SUMMIT dir=(.*)$/\1/p' "$log" | tail -1)"
if [ -n "$host" ] && [ -n "$dir" ]; then
  mkdir -p "$to"
  rsync -a "$host:$dir/" "$to/"
  echo "evidence: $to (from $host)"
fi
exit $status
