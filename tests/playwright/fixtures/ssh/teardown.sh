#!/usr/bin/env bash
# SSH fixture teardown — stops and removes the container.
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

echo "==> Stopping all SSH fixture containers..."
compose down
compose rm -f 2>/dev/null || true

# Remove only repository-owned fixture state. Never inspect or modify user/system SSH files.
SSH_STATE_DIR="$SCRIPT_DIR/../../.ssh-test-state"
if [ -d "$SSH_STATE_DIR" ]; then
    rm -f "$SSH_STATE_DIR/config.posix" "$SSH_STATE_DIR/config.windows" "$SSH_STATE_DIR/known_hosts"
    rmdir "$SSH_STATE_DIR" 2>/dev/null || true
    echo "==> Isolated SSH test state removed."
fi

echo "==> SSH fixture cleaned up."
