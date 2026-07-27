#!/usr/bin/env bash
# SSH fixture entrypoint: start sshd + optionally the workspace server daemon

set -e

echo "==> SSH fixture starting (AUTH_MODE=${SSH_AUTH_MODE:-unknown})"

BEAGLE_DIR=/home/testuser/.beagle-term
SERVER_DLL="$BEAGLE_DIR/BeagleTerm.SessionServer.dll"
SERVER_BIN="$BEAGLE_DIR/workspace-server"

# Start the workspace server daemon:
#   - Framework-dependent: dotnet BeagleTerm.SessionServer.dll --daemon
#   - Self-contained (legacy): ./workspace-server --daemon
if [ -f "$SERVER_DLL" ]; then
    echo "==> Starting workspace server daemon (framework-dependent)..."
    su -c "PSHOME=/opt/microsoft/powershell/7 dotnet $SERVER_DLL --daemon" testuser &
    sleep 1
    echo "==> Workspace server started."
elif [ -x "$SERVER_BIN" ]; then
    echo "==> Starting workspace server daemon (self-contained)..."
    su -c "$SERVER_BIN --daemon" testuser &
    sleep 1
    echo "==> Workspace server started."
else
    echo "==> No workspace server found — skipping."
fi

# Start SSH server in foreground
exec /usr/sbin/sshd -D -e
