#!/usr/bin/env bash
# SSH fixture teardown: removes the SSH fixture containers this run owns (label
# tman.run=$TMAN_RUN_ID; see ../lifecycle.sh). Containers another run owns are left alone.
#
#   teardown.sh            the end of a run: this run's containers
#   teardown.sh --any      a manual purge: every SSH fixture container, whoever owns it
#   teardown.sh --purge    --any, and the isolated SSH client state under .ssh-test-state too
#
# On Windows (Git Bash / MSYS), delegates to WSL since Docker runs there.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=../lifecycle.sh
source "$SCRIPT_DIR/../lifecycle.sh"

NAMES=(
    beagleterm-ssh-fixture beagleterm-ssh-password beagleterm-ssh-multiauth beagleterm-ssh-noserver
    beagleterm-ssh-ed25519 beagleterm-ssh-ecdsa beagleterm-ssh-passphrase beagleterm-ssh-nodotnet beagleterm-ssh-stock
    beagleterm-ssh-away beagleterm-ssh-mosh
)

mode="${1:-}"
echo "==> Removing SSH fixture containers (tman run '${RUN_ID:-<none>}'${mode:+, $mode})..."
if [ "$mode" = "--any" ] || [ "$mode" = "--purge" ]; then
    release_fixtures --any "${NAMES[@]}"
else
    release_fixtures "${NAMES[@]}"
fi
# The compose network goes once nothing is attached to it; while another run's containers use
# it, removal fails and it stays.
docker_cmd network rm ssh_default >/dev/null 2>&1 || true

# The client state is deterministic and repository-owned, and a backend that outlives the run
# may still read it, so only a purge removes it. Never touches user/system SSH files.
if [ "$mode" = "--purge" ]; then
    SSH_STATE_DIR="$SCRIPT_DIR/../../.ssh-test-state"
    if [ -d "$SSH_STATE_DIR" ]; then
        rm -f "$SSH_STATE_DIR/config.posix" "$SSH_STATE_DIR/config.windows" "$SSH_STATE_DIR/known_hosts"
        rmdir "$SSH_STATE_DIR" 2>/dev/null || true
        echo "==> Isolated SSH test state removed."
    fi
fi

echo "==> SSH fixture teardown done."
