#!/bin/bash
# Model-based state tests for the fleet manager in the BeagleTerm daemon: statewalk checks each model in
# tests/Statewalk/fleet/models, generates its scenarios (every transition, every pair, every refusal) and
# drives the daemon's own fleet handlers through them, comparing what they show with the model after every
# step.
#
#   tests/Statewalk/fleet/run.sh [--tlc] [model...]   (default: every model; output in .statewalk/fleet/)
#
# Needs dotnet and statewalk (a private .NET tool, see tests/Statewalk/fleet/README.md); without statewalk it
# says so and exits 4, never a pass or a fail. --tlc also model-checks each model with TLC, in a container
# (--rm, --network none, labelled with the tman run), so it needs docker and tman.
#
# Isolation: the driver hosts the handlers in its own process on a test clock, in a temp directory, with
# BEAGLETERM_INSTANCE=statewalk and its own log; it opens no socket and never reaches a running daemon, the
# user's desktops or the fleet's machines (tman is faked).
# Exit: 0 every model passed (not-checked scenarios included), 1 a failure, 2 a model or scenario error,
# 3 a driver or tool fault, 4 not run.
set -uo pipefail
here=$(cd "$(dirname "$0")" && pwd); repo=$(cd "$here/../../.." && pwd)
tlc=0; models=()
for a in "$@"; do case "$a" in --tlc) tlc=1 ;; -h|--help) sed -n '2,19p' "$0"; exit 0 ;; *) models+=("$a") ;; esac; done
[ ${#models[@]} -gt 0 ] || models=(lease overuse)

sw=${STATEWALK:-$(command -v statewalk || true)}
[ -n "$sw" ] || { echo "not run: statewalk is not installed (see tests/Statewalk/fleet/README.md)"; exit 4; }
command -v dotnet >/dev/null || { echo "not run: dotnet is not installed"; exit 4; }

out=$repo/.statewalk/fleet; rm -rf "$out"; mkdir -p "$out"
echo "statewalk: building the driver (and the daemon it hosts)"
dotnet build "$here/Fleet.Statewalk.Driver" -c Release -o "$out/driver" -v q --nologo >"$out/build-driver.log" 2>&1 \
  || { tail -30 "$out/build-driver.log"; echo "not run: the driver did not build"; exit 4; }

status=0
worse() { [ "$1" -gt "$status" ] && [ "$1" -ne 4 ] && status=$1; return 0; }
for m in "${models[@]}"; do
  model=$here/models/$m.kdl; dir=$out/$m; mkdir -p "$dir"
  [ -f "$model" ] || { echo "statewalk: no model $model"; status=2; continue; }
  "$sw" check "$model" --out "$dir/model" >"$dir/check.txt" 2>&1; rc=$?; worse $rc
  echo "== $m: check: $(grep -m1 'reachable states with data,' "$dir/check.txt" || grep -m1 'reachable states,' "$dir/check.txt") (exit $rc)"
  if [ $tlc = 1 ]; then
    # The container is labelled with the tman run it belongs to, so outside one this enters one.
    if [ -n "${TMAN_RUN_ID:-}" ]; then "$sw" tlc "$model" --out "$dir/model" --json >"$dir/tlc.json" 2>"$dir/tlc.txt"
    else tman run --name "statewalk-tlc-fleet-$m" --no-queue -- "$sw" tlc "$model" --out "$dir/model" --json >"$dir/tlc.json" 2>"$dir/tlc.txt"; fi
    rc=$?; worse $rc
    echo "   tlc: $(python3 -c "import json,sys; d=json.load(open('$dir/tlc.json')); print('completed' if d.get('completed') else 'NOT completed', d.get('distinctStates'), 'distinct,', d.get('statesGenerated'), 'generated,', len(d.get('findings') or []), 'findings')" 2>/dev/null || tail -3 "$dir/tlc.txt") (exit $rc)"
  fi
  "$sw" gen "$model" --out "$dir/features" >"$dir/gen.txt" 2>&1 || { worse 2; cat "$dir/gen.txt"; continue; }
  # No --refusals: refusals.feature already tries every forbidden attempt once per reachable world, and
  # probing after every step lets one refusal that disagrees end every scenario that reaches its state.
  "$sw" run "$model" "$dir/features" --driver "dotnet $out/driver/Fleet.Statewalk.Driver.dll" --adapter rpc \
    --deadline 60 --junit "$dir/junit.xml" --coverage "$dir/coverage.json" \
    >"$dir/run.txt" 2>"$dir/driver.log"; rc=$?; worse $rc
  echo "   run: $(grep -E '^[0-9]+ scenarios' "$dir/run.txt" | tail -1) (exit $rc)"
  grep -E '^(FAILED|ERROR)' "$dir/run.txt" | head -8 | sed 's/^/     /'
done
echo "statewalk: results in $out (exit $status)"
exit $status
