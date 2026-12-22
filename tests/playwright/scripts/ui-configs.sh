#!/bin/bash
# The review run of tests/ui-configs.spec.ts: every screen in every configuration, pictured, with the faults it
# measured, in $OUT (default ./ui-configs-out at the repo root). Its own app instance and stack, on free ports: two
# runs can share a machine. SPECS names other specs to run in the same stack. Without BEAGLE_E2E_UI_SWEEP_OUT the spec writes nothing and fails on a fault.
#
#   fleet-run --name ui-configs -- tests/playwright/scripts/ui-configs.sh
set -uo pipefail
root=$(cd "$(dirname "$0")/../../.." && pwd)
OUT=${OUT:-$root/ui-configs-out}
rm -rf "$OUT"; mkdir -p "$OUT"
app=$(mktemp -d "${TMPDIR:-/tmp}/beagle-ui-configs-app.XXXXXX")
trap 'rm -rf "$app"' EXIT

cd "$root"
pnpm --dir src/BeagleTerm.Frontend install --frozen-lockfile >/dev/null
pnpm --dir tests/playwright install --frozen-lockfile >/dev/null
pnpm --dir tests/playwright exec playwright install chromium >/dev/null

# Every app location in a throwaway root, and a named instance: nothing of a developer's (or another run's)
# database, sockets or daemon is touched.
export BEAGLE_DATA_DIR=$app/data BEAGLE_STATE_DIR=$app/state BEAGLE_LOG_DIR=$app/logs BEAGLE_CRASH_DIR=$app/crash
export BEAGLE_TRANSCRIPT_DIR=$app/transcripts BEAGLE_PLUGINS_DIR=$app/plugins BEAGLE_HISTORY_FILE=$app/history.txt
export BEAGLE_PATHS_FILE=$app/paths.conf.absent
export BEAGLE_PLAYWRIGHT_BUILD_ROOT=${BEAGLE_PLAYWRIGHT_BUILD_ROOT:-$app/build} BEAGLE_SKIP_SESSION_SERVER_BUILD=true BEAGLE_SKIP_FIXTURE_SETUP=true
export CI=true BEAGLE_E2E_INSTANCE=${BEAGLE_E2E_INSTANCE:-ui$$}
free=($(node -e 'const n=require("net"),a=n.createServer(),b=n.createServer();a.listen(0,"127.0.0.1",()=>b.listen(0,"127.0.0.1",()=>{console.log(`${a.address().port} ${b.address().port}`);a.close();b.close()}))'))
export BACKEND_PORT=${BACKEND_PORT:-${free[0]}} BASE_URL=${BASE_URL:-http://127.0.0.1:${free[1]}}
export BEAGLE_E2E_UI_SWEEP_OUT=$OUT
command -v pwsh >/dev/null && export PSHOME=$(dirname "$(readlink -f "$(command -v pwsh)")")
pnpm --dir tests/playwright exec playwright test ${SPECS:-tests/ui-configs.spec.ts} --retries=0 --reporter=list "$@"
status=$?
exit $status
