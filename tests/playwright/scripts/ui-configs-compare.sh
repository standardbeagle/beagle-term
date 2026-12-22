#!/bin/bash
# Two review runs of the configuration sweep on one machine, before and after this branch's frontend changes:
#   ui-configs-out/first    one configuration, as a check of the sweep itself; anything it could not open ends the run
#   ui-configs-out/before   every configuration, with the frontend of $1 (a commit this checkout holds)
#   ui-configs-out/after    every configuration, with this checkout's frontend
#
#   fleet-run --name ui-configs -- tests/playwright/scripts/ui-configs-compare.sh <base commit>
set -uo pipefail
base=${1:?the commit whose frontend is the "before"}
root=$(cd "$(dirname "$0")/../../.." && pwd)
run=$root/tests/playwright/scripts/ui-configs.sh
out=$root/ui-configs-out
rm -rf "$out"; mkdir -p "$out"
now=$(git -C "$root" rev-parse HEAD) || exit 1
frontend() { git -C "$root" rm -rq --cached src/BeagleTerm.Frontend/src && rm -rf "$root/src/BeagleTerm.Frontend/src" && git -C "$root" checkout -q "$1" -- src/BeagleTerm.Frontend/src; }

# The backend is the same in all three runs: built once, outside the checkout (Directory.Build.props requires it).
build=$(mktemp -d "${TMPDIR:-/tmp}/beagle-ui-build.XXXXXX")
trap 'rm -rf "$build"' EXIT
export BEAGLE_PLAYWRIGHT_BUILD_ROOT=$build
node "$root/tests/playwright/fixtures/build-backend.mjs" > "$out/build.log" 2>&1 || { tail -20 "$out/build.log"; exit 1; }
export BEAGLE_E2E_BACKEND_BUILT=true

frontend "$base" || exit 1
BEAGLE_E2E_UI_SWEEP_ONLY=scaled150-1280x720-light OUT=$out/first "$run" -g 'every screen' || exit 1
node -e '
  const r = JSON.parse(require("fs").readFileSync(process.argv[1], "utf8"));
  const shots = require("fs").readdirSync(process.argv[2]).filter((f) => f.endsWith(".png") && !f.startsWith("FAILED")).length;
  console.log(`[compare] first look: ${shots} pictures, ${r.notes.length} screens not opened`);
  for (const n of r.notes) console.log("[compare]   " + n);
  process.exit(shots >= 25 && r.notes.length <= 6 ? 0 : 1);' "$out/first/faults-work.json" "$out/first" || { echo "[compare] the sweep does not work yet: stopping"; exit 3; }

OUT=$out/before "$run"; b=$?
frontend "$now" || exit 1
OUT=$out/after "$run"; a=$?
echo "[compare] before exit $b, after exit $a"
exit $((b || a))
