#!/usr/bin/env bash
# Docker fixture teardown — stops and removes the container.
# On Windows (Git Bash / MSYS), delegates to WSL since Docker runs there.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

compose() {
    if [[ "$(uname -s)" == MINGW* || "$(uname -s)" == MSYS* ]]; then
        local wsl_dir="/mnt${SCRIPT_DIR}"
        wsl -e bash -c "cd $wsl_dir && docker compose $*"
    else
        docker compose -f "$SCRIPT_DIR/docker-compose.yml" "$@"
    fi
}

echo "==> Stopping Docker fixture container..."
compose down
compose rm -f 2>/dev/null || true

echo "==> Docker fixture cleaned up."
