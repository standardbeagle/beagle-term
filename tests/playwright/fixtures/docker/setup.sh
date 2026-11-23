#!/usr/bin/env bash
# Docker fixture setup — creates the container for PTY session tests for THIS test run.
# Lifecycle (../lifecycle.sh): the container belongs to the run in TMAN_RUN_ID, carries the label
# tman.run=<id>, and is removed by teardown.sh when that run ends (tman removes it if the run
# dies first). A container another live run owns is waited for; any other one is replaced.
# On Windows (Git Bash / MSYS), delegates to WSL since Docker runs there.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=../lifecycle.sh
source "$SCRIPT_DIR/../lifecycle.sh"

compose() { compose_in "$SCRIPT_DIR" "$@"; }

NAME=beagleterm-docker-fixture

warn_if_unowned
claim_fixtures "$NAME"
if $FIXTURES_REUSABLE; then
    echo "==> Docker fixture is already up for this run."
    exit 0
fi

# Same rule as ssh/setup.sh: no image rebuild when nothing in this directory changed since the
# last successful build. BEAGLE_FIXTURE_REBUILD=1 forces it; a missing image is built regardless.
STAMP_FILE="$SCRIPT_DIR/../../.ssh-test-state/docker-pty-build.stamp"
stamp=$(cd "$SCRIPT_DIR" && find . -maxdepth 1 -type f -printf '%P %s %T@\n' | LC_ALL=C sort | sha256sum | cut -d' ' -f1)
if [ "${BEAGLE_FIXTURE_REBUILD:-0}" = "1" ] || [ "$(cat "$STAMP_FILE" 2>/dev/null)" != "$stamp" ]; then
    echo "==> Building Docker test fixture image..."
    compose build
fi

echo "==> Starting Docker fixture container (tman run '${RUN_ID:-<none>}')..."
compose up -d
mkdir -p "$(dirname "$STAMP_FILE")"
echo "$stamp" > "$STAMP_FILE"

echo "==> Waiting for container to be ready..."
for i in {1..15}; do
    if docker_cmd inspect "$NAME" --format '{{.State.Running}}' 2>/dev/null | grep -q true; then
        echo "==> Docker fixture is ready!"
        echo "==> Container: $NAME"
        exit 0
    fi
    echo "    Waiting... ($i/15)"
    sleep 1
done

echo "==> ERROR: Docker fixture did not start in time"
compose logs
exit 1
