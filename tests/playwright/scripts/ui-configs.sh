#!/bin/bash
# The review run of the tests/ui-configs*.spec.ts files: every screen in every configuration, pictured, with the faults each
# test measured, in $OUT (default ./ui-configs-out at the repo root). Its own app instance and stack, on free ports: two
# runs can share a machine. SPECS names other specs to run in the same stack. A fault does not fail this run; a screen
# that did not open does. Without BEAGLE_E2E_UI_SWEEP_OUT (`tman e2e1 tests/ui-configs.spec.ts`) the specs write nothing
# and fail on a fault.
#
# $OUT must be empty or missing: nothing already there is removed.
#
#   fleet-run --name ui-configs -- tests/playwright/scripts/ui-configs.sh
set -uo pipefail
root=$(cd "$(dirname "$0")/../../.." && pwd) || exit 2
OUT=${OUT:-$root/ui-configs-out}
mkdir -p "$OUT" || exit 2
OUT=$(cd "$OUT" && pwd) || exit 2 # the specs run in another folder
if [ -n "$(ls -A "$OUT")" ]; then echo "ui-configs: $OUT is not empty; name another folder in OUT or empty it" >&2; exit 2; fi
app=$(mktemp -d "${TMPDIR:-/tmp}/beagle-ui-configs-app.XXXXXX") || exit 2
trap 'rm -rf "$app"' EXIT
mkdir "$app/claude" || exit 2

cd "$root" || exit 2
pnpm --dir src/BeagleTerm.Frontend install --frozen-lockfile >/dev/null || exit 2
pnpm --dir tests/playwright install --frozen-lockfile >/dev/null || exit 2
pnpm --dir tests/playwright exec playwright install chromium >/dev/null || exit 2

# Every app location in a throwaway root, one worker, and an instance and ports of this run's own whatever the caller's
# environment says: nothing of a developer's (or another run's) database, sockets or daemon is touched.
export BEAGLE_DATA_DIR=$app/data BEAGLE_STATE_DIR=$app/state BEAGLE_LOG_DIR=$app/logs BEAGLE_CRASH_DIR=$app/crash
export BEAGLE_TRANSCRIPT_DIR=$app/transcripts BEAGLE_PLUGINS_DIR=$app/plugins BEAGLE_HISTORY_FILE=$app/history.txt
export BEAGLE_SCREENS_DIR=$app/screens CLAUDE_CONFIG_DIR=$app/claude
export BEAGLE_PATHS_FILE=$app/paths.conf.absent BEAGLE_DEV_TOKEN_FILE=$app/devserver.token
export BEAGLE_PLAYWRIGHT_BUILD_ROOT=${BEAGLE_PLAYWRIGHT_BUILD_ROOT:-$app/build} BEAGLE_SKIP_SESSION_SERVER_BUILD=true BEAGLE_SKIP_FIXTURE_SETUP=true
export CI=true BEAGLE_E2E_WORKERS=1 BEAGLE_E2E_INSTANCE=ui$$
free=($(node -e 'const n=require("net"),a=n.createServer(),b=n.createServer();a.listen(0,"127.0.0.1",()=>b.listen(0,"127.0.0.1",()=>{console.log(`${a.address().port} ${b.address().port}`);a.close();b.close()}))'))
[ ${#free[@]} -eq 2 ] || { echo "ui-configs: no free ports" >&2; exit 2; }
export BACKEND_PORT=${free[0]} BASE_URL=http://127.0.0.1:${free[1]}
export BEAGLE_E2E_UI_SWEEP_OUT=$OUT
command -v pwsh >/dev/null && export PSHOME=$(dirname "$(readlink -f "$(command -v pwsh)")")
pnpm --dir tests/playwright exec playwright test ${SPECS:-tests/ui-configs.spec.ts tests/ui-configs-more.spec.ts tests/ui-configs-states.spec.ts} --retries=0 --reporter=list "$@"
