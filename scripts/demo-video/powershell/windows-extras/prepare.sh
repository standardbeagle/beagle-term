#!/usr/bin/env bash
# Build the SSH host image the windows-extras upstream runs (record.sh calls this before recording:
# the engine waits only briefly for the upstream, and the first build of this image takes minutes).
set -euo pipefail
repo="$(cd "$(dirname "$0")/../../../.." && pwd)"
image=bt-demo-ssh-host:keyauth
docker image inspect "$image" >/dev/null 2>&1 && exit 0
docker build -q --build-arg AUTH_MODE=keyauth -t "$image" "$repo/tests/playwright/fixtures/ssh"
