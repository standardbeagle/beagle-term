#!/usr/bin/env bash
# Record a video on a fleet runner and copy the finished files back here.
#
#   scripts/demo-video/fleet.sh survival [engine flags]
#   scripts/demo-video/fleet.sh --rehearse survival/segments/detach.mjs [more.mjs]   # screenshots, no video
#
# fleet-run ships this checkout (uncommitted work included) to whichever runner has room, runs
# record.sh there under a booking, and this script then copies <name>/ from the runner into
# BEAGLE_DEMO_PULL_TO (default ./scripts/demo-video/out/deliver). The fleet-run worktree is named
# FLEET_NAME (default bt-demo-videos) and kept, so the next recording's .NET build is incremental;
# `fleet-run done --name <FLEET_NAME>` when the work is over. Use your own FLEET_NAME when another
# agent records at the same time.
#
# Booking: Chromium + its encoder + ffmpeg + the stack. The stack runs in a docker container,
# outside the run's cgroup, so it is capped by docker instead (BEAGLE_DEMO_STACK_CPUS, default 3; BEAGLE_DEMO_STACK_MEM, 4g)
# and counted in --cores here.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
name="${FLEET_NAME:-bt-demo-videos}"
log=$(mktemp)
trap 'rm -f "$log"' EXIT
ssh_opts=(-o BatchMode=yes -o UserKnownHostsFile=/dev/null -o StrictHostKeyChecking=no -o LogLevel=ERROR)
run() { fleet-run --dirty --name "$name" --kind e2e --cores "${FLEET_CORES:-4}" --mem "${FLEET_MEM:-5G}" -- "$1" 2>&1 | tee "$log"; }

if [ "${1:-}" = --rehearse ]; then
  shift
  run "node scripts/demo-video/start-demo-stack.mjs --prepare && rm -rf scripts/demo-video/out/rehearsal && . scripts/demo-video/lib/port.sh && claim_demo_port && node scripts/demo-video/rehearse.mjs$(printf ' %q' "$@")"
  line=$(grep -a '^REHEARSAL ' "$log" | tail -1)
  [ -n "$line" ] || { echo "[fleet] rehearsal did not finish" >&2; exit 1; }
  host=$(sed -E 's/.*host=([^ ]+).*/\1/' <<<"$line"); dir=$(sed -E 's/.*dir=([^ ]+).*/\1/' <<<"$line")
  dest="${BEAGLE_DEMO_REHEARSAL_TO:-$here/out/rehearsal}"
  rm -rf "$dest"; mkdir -p "$(dirname "$dest")"
  scp -q -r "${ssh_opts[@]}" "$host:$dir" "$dest"
  echo "[fleet] screenshots -> $dest"; exit 0
fi

demo="${1:?usage: fleet.sh <demo-dir> [engine flags] | --rehearse <segment.mjs...>}"; shift
pull_to="${BEAGLE_DEMO_PULL_TO:-$here/out/deliver}"
run "BEAGLE_DEMO_DELIVER=\$HOME/bt-demos-out KEEP_TAKES=${KEEP_TAKES:-} POSTER_AT=${POSTER_AT:-} scripts/demo-video/record.sh $demo$(printf ' %q' "$@")"
line=$(grep -a '^DELIVERED ' "$log" | tail -1)
[ -n "$line" ] || { echo "[fleet] no DELIVERED line; nothing to copy" >&2; exit 1; }
host=$(sed -E 's/.*host=([^ ]+).*/\1/' <<<"$line")
dir=$(sed -E 's/.*dir=([^ ]+).*/\1/' <<<"$line")
mkdir -p "$pull_to"
scp -q -r "${ssh_opts[@]}" "$host:$dir" "$pull_to/"
ssh "${ssh_opts[@]}" "$host" "rm -rf '$dir'"
echo "[fleet] $(basename "$dir") -> $pull_to/$(basename "$dir")"
