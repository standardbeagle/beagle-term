#!/bin/bash
# Run from the repo root: bash src/BeagleTerm.Frontend/shots/run-containers.sh <label> — installs, serves the frontend,
# screenshots the container harness (containers.html) in both themes and input positions, prints SHOT <name> <base64>.
set -e
label=$1
root=$(pwd)
(cd src/BeagleTerm.Frontend && pnpm install --frozen-lockfile >/dev/null 2>&1)
(cd tests/playwright && pnpm install --frozen-lockfile >/dev/null 2>&1 && npx playwright install chromium >/dev/null 2>&1)
cd src/BeagleTerm.Frontend
npx vite --port 5399 --host 127.0.0.1 --strictPort >/tmp/vite-$$.log 2>&1 &
vp=$!
trap 'kill $vp 2>/dev/null' EXIT
for i in $(seq 60); do curl -sf http://127.0.0.1:5399/shots/containers.html >/dev/null && break; sleep 1; done
PW_FROM="$root/tests/playwright/package.json" node "shots/${SHOT_SCRIPT:-take-containers.mjs}" "$label"
