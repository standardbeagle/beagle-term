#!/usr/bin/env bash
# Docker fixture teardown: removes the PTY fixture container if this run owns it (label
# tman.run=$TMAN_RUN_ID; see ../lifecycle.sh). `teardown.sh --any` removes it whoever owns it.
# On Windows (Git Bash / MSYS), delegates to WSL since Docker runs there.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=../lifecycle.sh
source "$SCRIPT_DIR/../lifecycle.sh"

echo "==> Removing Docker fixture container (tman run '${RUN_ID:-<none>}'${1:+, $1})..."
if [ "${1:-}" = "--any" ] || [ "${1:-}" = "--purge" ]; then
    release_fixtures --any beagleterm-docker-fixture
else
    release_fixtures beagleterm-docker-fixture
fi
docker_cmd network rm docker_default >/dev/null 2>&1 || true

echo "==> Docker fixture teardown done."
