#!/usr/bin/env bash
# Record a video on a fleet runner and copy the finished files back here.
#
#   scripts/demo-video/fleet.sh close-the-window [engine flags]
#   scripts/demo-video/fleet.sh --rehearse close-the-window/segments/window.mjs [more.mjs]   # screenshots, no video
#
# fleet-run ships this checkout (uncommitted work included) to whichever runner has room, runs
# record.sh there under a booking, and this script then copies <name>/ from the runner into
# BEAGLE_DEMO_PULL_TO (default ./scripts/demo-video/out/deliver). The fleet-run worktree is named
# FLEET_NAME (default bt-demo-videos) and kept, so the next recording's .NET build is incremental;
# FLEET_HOST keeps it on one runner (its fonts are in the picture).
# `fleet-run done --name <FLEET_NAME>` when the work is over. Use your own FLEET_NAME when another
# agent records at the same time.
#
# Booking: 3 cores and 3 GB, for a film with SSH hosts 4 cores and 3.5 GB. The app runs in a docker container, outside the run's
# cgroup, so docker caps it: 2 cores and 2 GB (BEAGLE_DEMO_STACK_CPUS, _MEM), and each SSH host 0.65 and 256 MB. The booking
# has room for these caps and what the recording uses beside them, 0.7 cores and 0.7 GB. Measured on 2 Jan 2027 in 15 recordings
# of four films: run and containers together 1.3 to 1.8 cores on average and at most 2.2 GB. Only the cut, when the containers
# are gone, goes past it for a few seconds where the runner has room: 5 cores, 2.9 on average. FLEET_CORES and FLEET_MEM book another size.
#
# FLEET_MAX_TIME limits the run itself, without the wait for room: 45 minutes, and 30 more for each further film of --each.
# The films come back whole or not at all. One that could not be copied stays on the runner, in ~/bt-demos-out/<FLEET_NAME>, until
# the next recording of that film under this name replaces it. Of a recording that failed, its stage and what it gathered come back to
# out/failed/<name>/, with the log of the run.
#
# BEAGLE_DEMO_SUMMIT=1 has the summit panel score how each film was made. The runner gathers the evidence; the judges are
# asked here, where their accounts are (summit-review.sh). Evidence and scores land in out/summit/<name>/.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
name="${FLEET_NAME:-bt-demo-videos}"
log=$(mktemp)
# The voice is spoken here, where the key is, and travels as sound: a copy in .voice-<FLEET_NAME>/, which git
# does not ignore, so that fleet-run ships it. It is gone when this script ends. Each run has its own: a run that
# ends must not take the voice of one that still waits to be shipped.
ship="$here/.voice-$name"
trap 'rm -rf "$log" "$ship"' EXIT
speak() {
  if [ -n "${MINIMAX_API_KEY:-${MINIMAX_AUTH_TOKEN:-}}" ]; then node "$here/lib/voice.mjs" "$1"
  else echo "[fleet] no MiniMax key: using the lines already spoken for $1" >&2; fi
  [ -d "$here/out/voice/$1/cache" ] || { echo "[fleet] $1 has no voice yet: beaglectl secret run MINIMAX_AUTH_TOKEN -- $0 $1" >&2; exit 1; }
  mkdir -p "$ship/$1"; cp "$here/out/voice/$1/cache"/* "$ship/$1/"
}
ssh_opts=(-o BatchMode=yes -o UserKnownHostsFile=/dev/null -o StrictHostKeyChecking=no -o LogLevel=ERROR
  -o ConnectTimeout=15 -o ServerAliveInterval=15 -o ServerAliveCountMax=4)
# When each step here began, for the review.
declare -A began; at() { began[$1]=$EPOCHREALTIME; }
# The runner as ssh knows it, from fleet-run's own last line: what a machine calls itself need not resolve here.
ran_on() { grep -aoE '^fleet-run: .* on [^ ]+: exit ' "$log" | tail -1 | sed -E 's/.* on ([^ ]+): exit $/\1/' || true; }
max_time=45m; cores=3; mem=3G
run() { at ran; fleet-run --dirty ${FLEET_HOST:+--host "$FLEET_HOST"} --name "$name" --kind e2e --cores "${FLEET_CORES:-$cores}" --mem "${FLEET_MEM:-$mem}" --max-time "${FLEET_MAX_TIME:-$max_time}" -- "$1" 2>&1 | tee "$log"; }
bring() {   # bring <folder on the runner> <folder here>: all of it takes the place of what was here, or nothing does
  local new; new="$(dirname "$2")/.$(basename "$2").new-$name"
  [ -n "$host" ] || { echo "[fleet] fleet-run did not say which runner it used" >&2; return 1; }
  rm -rf "$new"; mkdir -p "$(dirname "$2")"
  if timeout --kill-after=10s 10m scp -q -r "${ssh_opts[@]}" "$host:$1" "$new"; then rm -rf "$2" && mv "$new" "$2"
  else rm -rf "$new"; return 1; fi
}

# What these demos need together: one build, with the payloads and the SSH host's image if any of them connects to a host,
# and the booking, which then has room for the hosts too. Sets prepare, cores and mem.
plan() {   # plan <demo dir>...
  local d upstream=start-demo-stack.mjs remote=""
  for d in "$@"; do
    ! grep -qs '"remotePayloads": *true' "$here/$d/demo.json" || remote="BEAGLE_DEMO_REMOTE=1 "
    ! grep -qs '"upstream": *"[^"]*ssh-host.mjs"' "$here/$d/demo.json" || { upstream=lib/ssh-host.mjs; cores=4; mem=3584M; }
  done
  prepare="${remote}timeout --kill-after=30s 20m node scripts/demo-video/$upstream --prepare"
}
if [ "${1:-}" = --rehearse ]; then
  shift
  demos=(); for seg in "$@"; do demos+=("$(dirname "$(dirname "$seg")")"); done
  plan "${demos[@]}"
  run "$prepare && rm -rf scripts/demo-video/out/rehearsal && . scripts/demo-video/lib/port.sh && claim_demo_port && node scripts/demo-video/rehearse.mjs$(printf ' %q' "$@")" && failed=0 || failed=1   # the screenshots of a failed one say why
  line=$(grep -a '^REHEARSAL ' "$log" | tail -1) || true
  [ -n "$line" ] || { echo "[fleet] rehearsal did not finish" >&2; exit 1; }
  host=$(ran_on); dir=$(sed -E 's/.*dir=([^ ]+).*/\1/' <<<"$line")
  dest="${BEAGLE_DEMO_REHEARSAL_TO:-$here/out/rehearsal}"
  bring "$dir" "$dest" || { echo "[fleet] the screenshots could not be copied; they are on ${host:-the runner} in $dir" >&2; exit 1; }
  echo "[fleet] screenshots -> $dest"; exit "$failed"
fi

at speak
pull_to="${BEAGLE_DEMO_PULL_TO:-$here/out/deliver}"
rec="${BEAGLE_DEMO_SUMMIT:+BEAGLE_DEMO_SUMMIT=collect }BEAGLE_DEMO_VOICE=$(basename "$ship") BEAGLE_DEMO_DELIVER=\$HOME/bt-demos-out/$name KEEP_TAKES=${KEEP_TAKES:-} POSTER_AT=${POSTER_AT:-} scripts/demo-video/record.sh"
# What was set here for the recording; another engine or renderer than the pinned one (fetch-engine.sh; agnt's site/screenshots/README.md), named for the runner.
for v in BEAGLE_DEMO_ANIMATION BEAGLE_DEMO_TAKE_TIMEOUT BEAGLE_DEMO_STACK_CPUS BEAGLE_DEMO_STACK_MEM AGNT_ENGINE_REF AGNT_ENGINE_DIR AGNT_DEMO_RENDERER AGNT_FILMCUT; do [ -z "${!v:-}" ] || rec="$v=$(printf %q "${!v}") $rec"; done
if [ "${1:-}" = --each ]; then
  # Several demos, one after another in ONE fleet run (one booking, one build): a shared runner is
  # not asked for a slot per video. A demo that fails does not stop the ones after it; a build that fails does.
  shift
  [ $# -gt 0 ] || { echo "usage: fleet.sh --each <demo-dir...>" >&2; exit 2; }
  for d in "$@"; do speak "${d%/}"; done
  max_time=$((15 + 30 * $#))m
  plan "$@"
  run "$prepare || { echo '[fleet] the build FAILED: no film was recorded'; exit 1; }; $(for d in "$@"; do printf 'BEAGLE_DEMO_SKIP_PREPARE=1 %s %q || echo "[fleet] %s FAILED"; ' "$rec" "$d" "$d"; done)" && ended=0 || ended=$?
else
  demo="${1:?usage: fleet.sh <demo-dir> [engine flags] | --each <demo-dir...> | --rehearse <segment.mjs...>}"; shift
  speak "${demo%/}"
  plan "$demo"   # record.sh builds for its one film itself
  run "$rec $demo$(printf ' %q' "$@")" && ended=0 || ended=$?
fi
at copy
host=$(ran_on)
failed=$ended
! grep -a '^\[fleet\] .* FAILED' "$log" >&2 || failed=1
evidence=$(grep -a '^EVIDENCE ' "$log") || true    # a line for each film that was begun
lines=$(grep -a '^DELIVERED ' "$log") || true      # and for each that was finished
[ -n "$lines" ] || { echo "[fleet] no DELIVERED line, so there is no film to copy (fleet-run: exit $ended)" >&2; [ "$failed" != 0 ] || failed=1; }
mapfile -t dirs < <(sed -nE 's/.* dir=([^ ]+).*/\1/p' <<<"$lines")
for dir in "${dirs[@]}"; do
  film=$(basename "$dir")
  if bring "$dir" "$pull_to/$film"; then
    echo "[fleet] $film -> $pull_to/$film"
    timeout 60 ssh -n "${ssh_opts[@]}" "$host" "rm -rf '$dir'" || echo "[fleet] $host still has its copy: $dir" >&2
  else
    failed=1
    echo "[fleet] $film is recorded but could not be copied. It stays on ${host:-the runner} in $dir until $film is recorded again: scp -r ${host:-<runner>}:$dir $pull_to/" >&2
  fi
done
at end
# "waited 1h02m", "waited 8m58s" or "waited 51s" in fleet-run's own last line.
waited=$(grep -aoE '^fleet-run: .*: exit .*, waited [0-9hms]+' "$log" | tail -1 | sed 's/.* //') || waited=""
while read -r _ film dir; do
  [ -n "$dir" ] || continue
  film=${film#film=}; dir=${dir#dir=}
  if grep -qF "/$film duration=" <<<"$lines"; then finished=1; to="$here/out/summit/$film"; else finished=""; to="$here/out/failed/$film"; fi
  [ -n "${BEAGLE_DEMO_SUMMIT:-}" ] || [ -z "$finished" ] || continue
  if ! bring "$dir" "$to"; then
    echo "[fleet] what the recording of $film gathered could not be copied; it is on ${host:-the runner} in $dir" >&2; continue
  fi
  node -e '
    const [speak, ran, copy, end] = process.argv.slice(1, 5).map(Number);
    const waited = [...process.argv[5].matchAll(/(\d+)([hms])/g)].reduce((s, [, n, unit]) => s + n * {h: 3600, m: 60, s: 1}[unit], 0);
    console.log(JSON.stringify({"speak the narration": ran - speak, "fleet-run: ship, wait for room, record": copy - ran,
      "of which waiting for room": waited, "copy the films back": end - copy}));
  ' "${began[speak]}" "${began[ran]}" "${began[copy]}" "${began[end]}" "$waited" > "$to/fleet.json" || true
  if [ -n "$finished" ]; then "$here/summit-review.sh" "$to" </dev/null || true
  else
    cp "$log" "$to/fleet.log"
    python3 "$here/lib/evidence.py" report "$to" > "$to/evidence.md" || true
    echo "[fleet] $film FAILED in the stage \"$(cut -f2 "$to/stages.tsv" | grep -vx failed | tail -n 1)\": $to (evidence.md, fleet.log)" >&2
  fi
done <<<"$evidence"
exit "$failed"
