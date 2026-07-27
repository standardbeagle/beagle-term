#!/usr/bin/env bash
# Docker fixture setup — builds and starts the container for PTY session tests.
# On Windows (Git Bash / MSYS), delegates to WSL since Docker runs there.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

# Helper: run a docker compose command, routing through WSL on Windows
compose() {
    if [[ "$(uname -s)" == MINGW* || "$(uname -s)" == MSYS* ]]; then
        local wsl_dir="/mnt${SCRIPT_DIR}"
        wsl -e bash -c "cd $wsl_dir && docker compose $*"
    else
        docker compose -f "$SCRIPT_DIR/docker-compose.yml" "$@"
    fi
}

docker_cmd() {
    if [[ "$(uname -s)" == MINGW* || "$(uname -s)" == MSYS* ]]; then
        wsl docker "$@"
    else
        docker "$@"
    fi
}

echo "==> Building Docker test fixture container..."
compose build

echo "==> Starting Docker fixture container..."
compose up -d

echo "==> Waiting for container to be ready..."
for i in {1..15}; do
    if docker_cmd inspect beagleterm-docker-fixture --format '{{.State.Running}}' 2>/dev/null | grep -q true; then
        echo "==> Docker fixture is ready!"
        echo "==> Container: beagleterm-docker-fixture"
        exit 0
    fi
    echo "    Waiting... ($i/15)"
    sleep 1
done

echo "==> ERROR: Docker fixture did not start in time"
compose logs
exit 1
