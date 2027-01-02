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
# Booking: Chromium + its encoder + ffmpeg + the stack. The stack runs in a docker container,
# outside the run's cgroup, so it is capped by docker instead (BEAGLE_DEMO_STACK_CPUS, default 3; BEAGLE_DEMO_STACK_MEM, 4g)
# and counted here. Measured on 31 Dec 2026: the run itself 0.9 to 1.8 cores and 2.2 GB, its containers 0.7 to 0.9 cores
# (short peaks of 3) and 1.6 GB. FLEET_CORES and FLEET_MEM book another size.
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
ssh_opts=(-o BatchMode=yes -o UserKnownHostsFile=/dev/null -o StrictHostKeyChecking=no -o LogLevel=ERROR)
# When each step here began, for the review.
declare -A began; at() { began[$1]=$EPOCHREALTIME; }
# The runner as ssh knows it, from fleet-run's own last line: what a machine calls itself need not resolve here.
ran_on() { grep -aoE '^fleet-run: .* on [^ ]+: exit ' "$log" | tail -1 | sed -E 's/.* on ([^ ]+): exit $/\1/'; }
run() { at ran; fleet-run --dirty ${FLEET_HOST:+--host "$FLEET_HOST"} --name "$name" --kind e2e --cores "${FLEET_CORES:-3}" --mem "${FLEET_MEM:-4G}" ${FLEET_MAX_TIME:+--max-time "$FLEET_MAX_TIME"} -- "$1" 2>&1 | tee "$log"; }

if [ "${1:-}" = --rehearse ]; then
  shift
  # A segment of a demo that connects to an SSH/WSL host ("remotePayloads": true) needs the payloads
  # that host is deployed from, as record.sh builds them for a recording.
  remote=""
  for seg in "$@"; do
    spec="$here/$(dirname "$(dirname "$seg")")/demo.json"
    [ -f "$spec" ] && grep -q '"remotePayloads": *true' "$spec" && remote="BEAGLE_DEMO_REMOTE=1 "
  done
  run "${remote}node scripts/demo-video/start-demo-stack.mjs --prepare && rm -rf scripts/demo-video/out/rehearsal && . scripts/demo-video/lib/port.sh && claim_demo_port && node scripts/demo-video/rehearse.mjs$(printf ' %q' "$@")" && failed=0 || failed=1   # the screenshots of a failed one say why
  line=$(grep -a '^REHEARSAL ' "$log" | tail -1)
  [ -n "$line" ] || { echo "[fleet] rehearsal did not finish" >&2; exit 1; }
  host=$(ran_on); dir=$(sed -E 's/.*dir=([^ ]+).*/\1/' <<<"$line")
  dest="${BEAGLE_DEMO_REHEARSAL_TO:-$here/out/rehearsal}"
  rm -rf "$dest"; mkdir -p "$(dirname "$dest")"
  scp -q -r "${ssh_opts[@]}" "$host:$dir" "$dest"
  echo "[fleet] screenshots -> $dest"; exit "$failed"
fi

at speak
pull_to="${BEAGLE_DEMO_PULL_TO:-$here/out/deliver}"
rec="${BEAGLE_DEMO_SUMMIT:+BEAGLE_DEMO_SUMMIT=collect }BEAGLE_DEMO_VOICE=$(basename "$ship") BEAGLE_DEMO_DELIVER=\$HOME/bt-demos-out KEEP_TAKES=${KEEP_TAKES:-} POSTER_AT=${POSTER_AT:-} scripts/demo-video/record.sh"
# Another engine or renderer than the pinned one (fetch-engine.sh; agnt's site/screenshots/README.md), named for the runner.
for v in AGNT_ENGINE_REF AGNT_ENGINE_DIR AGNT_DEMO_RENDERER AGNT_FILMCUT; do [ -z "${!v:-}" ] || rec="$v=$(printf %q "${!v}") $rec"; done
if [ "${1:-}" = --each ]; then
  # Several demos, one after another in ONE fleet run (one booking, one build): a shared runner is
  # not asked for a slot per video. A demo that fails does not stop the ones after it.
  shift
  [ $# -gt 0 ] || { echo "usage: fleet.sh --each <demo-dir...>" >&2; exit 2; }
  for d in "$@"; do speak "${d%/}"; done
  run "$(for d in "$@"; do printf '%s %q || echo "[fleet] %s FAILED"; BEAGLE_DEMO_SKIP_PREPARE=1 ' "$rec" "$d" "$d"; done) true"
else
  demo="${1:?usage: fleet.sh <demo-dir> [engine flags] | --each <demo-dir...> | --rehearse <segment.mjs...>}"; shift
  speak "${demo%/}"
  run "$rec $demo$(printf ' %q' "$@")"
fi
at copy
lines=$(grep -a '^DELIVERED ' "$log")
[ -n "$lines" ] || { echo "[fleet] no DELIVERED line; nothing to copy" >&2; exit 1; }
mkdir -p "$pull_to"
host=$(ran_on)
while read -r line; do
  dir=$(sed -E 's/.*dir=([^ ]+).*/\1/' <<<"$line")
  scp -q -r "${ssh_opts[@]}" "$host:$dir" "$pull_to/"
  ssh -n "${ssh_opts[@]}" "$host" "rm -rf '$dir'"
  echo "[fleet] $(basename "$dir") -> $pull_to/$(basename "$dir")"
done <<<"$lines"
at end
if [ -n "${BEAGLE_DEMO_SUMMIT:-}" ]; then
  # "waited 1h02m", "waited 8m58s" or "waited 51s" in fleet-run's own last line.
  waited=$(grep -aoE '^fleet-run: .*: exit .*, waited [0-9hms]+' "$log" | tail -1 | sed 's/.* //') || waited=""
  while read -r _ film dir; do
    to="$here/out/summit/${film#film=}"
    rm -rf "$to"; mkdir -p "$(dirname "$to")"
    scp -q -r "${ssh_opts[@]}" "$host:${dir#dir=}" "$to" || { echo "[summit] the evidence of ${film#film=} could not be copied" >&2; continue; }
    node -e '
      const [speak, ran, copy, end] = process.argv.slice(1, 5).map(Number);
      const waited = [...process.argv[5].matchAll(/(\d+)([hms])/g)].reduce((s, [, n, unit]) => s + n * {h: 3600, m: 60, s: 1}[unit], 0);
      console.log(JSON.stringify({"speak the narration": ran - speak, "fleet-run: ship, wait for room, record": copy - ran,
        "of which waiting for room": waited, "copy the films back": end - copy}));
    ' "${began[speak]}" "${began[ran]}" "${began[copy]}" "${began[end]}" "$waited" > "$to/fleet.json" || true
    "$here/summit-review.sh" "$to" </dev/null || true
  done < <(grep -a '^EVIDENCE ' "$log")
fi
grep -a '^\[fleet\] .* FAILED' "$log" >&2 && exit 1 || exit 0
