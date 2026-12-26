#!/bin/bash
# The UX gallery and perf report (tests/ux-gallery.spec.ts) on a Linux box, in its own app instance and stack:
# builds the frontend for its bundle sizes, starts its own backend + Vite (CI mode, one lane) on ports no dev
# stack uses, and writes everything to $OUT (default ./gallery-out at the repo root).
#
#   tests/playwright/scripts/ux-gallery.sh            # from the repo root
#   fleet-run --name ux-gallery -- tests/playwright/scripts/ux-gallery.sh
set -uo pipefail
root=$(cd "$(dirname "$0")/../../.." && pwd)
OUT=${OUT:-$root/gallery-out}
rm -rf "$OUT"; mkdir -p "$OUT"
app=$(mktemp -d "${TMPDIR:-/tmp}/beagle-gallery-app.XXXXXX")
trap 'rm -rf "$app"' EXIT

cd "$root"
pnpm --dir src/BeagleTerm.Frontend install --frozen-lockfile >/dev/null
# Bundle sizes: the production build's own report, minus the noise.
pnpm --dir src/BeagleTerm.Frontend build 2>&1 | grep -E '\.(js|css)\s' | sed -E 's/\x1b\[[0-9;]*m//g' > "$OUT/bundle.txt"
pnpm --dir tests/playwright install --frozen-lockfile >/dev/null
pnpm --dir tests/playwright exec playwright install chromium >/dev/null

# Every app location in a throwaway root, and a named instance: nothing of a developer's (or another run's)
# database, sockets or daemon is touched.
export BEAGLE_DATA_DIR=$app/data BEAGLE_STATE_DIR=$app/state BEAGLE_LOG_DIR=$app/logs BEAGLE_CRASH_DIR=$app/crash
export BEAGLE_TRANSCRIPT_DIR=$app/transcripts BEAGLE_PLUGINS_DIR=$app/plugins BEAGLE_SCREENS_DIR=$app/screens BEAGLE_HISTORY_FILE=$app/history.txt
export BEAGLE_PATHS_FILE=$app/paths.conf.absent
export BEAGLE_PLAYWRIGHT_BUILD_ROOT=$app/build BEAGLE_SKIP_SESSION_SERVER_BUILD=true BEAGLE_SKIP_FIXTURE_SETUP=true
export CI=true BEAGLE_E2E_INSTANCE=${BEAGLE_E2E_INSTANCE:-uxgallery}
export BACKEND_PORT=${BACKEND_PORT:-5490} BASE_URL=${BASE_URL:-http://127.0.0.1:5493}
export BEAGLE_E2E_GALLERY=1 BEAGLE_E2E_GALLERY_OUT=$OUT
command -v pwsh >/dev/null && export PSHOME=$(dirname "$(readlink -f "$(command -v pwsh)")")
pnpm --dir tests/playwright exec playwright test tests/ux-gallery.spec.ts --retries=0 --reporter=list
status=$?
cat "$OUT/bundle.txt" "$OUT/ux-perf.txt" 2>/dev/null
exit $status
