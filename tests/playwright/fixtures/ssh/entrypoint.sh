#!/usr/bin/env bash
# SSH fixture entrypoint: start sshd + optionally the workspace server daemon

set -e

echo "==> SSH fixture starting (AUTH_MODE=${SSH_AUTH_MODE:-unknown})"

# Remote session servers are scoped by instance (RemoteHostLayout): the default instance lives in
# ~/.beagle-term, a named one in ~/.beagle-term-<name> and is told its name through
# BEAGLETERM_INSTANCE, which picks its socket directory. setup.sh deploys the E2E backend's
# instance (`e2e`); a daemon started from that directory WITHOUT the variable would bind the
# default instance's socket, where the e2e backend never looks.
# MALLOC_ARENA_MAX=2 and DOTNET_EnableDiagnostics_Debugger=0 mirror RemoteHostLayout.WithInstance,
# so a fixture-started daemon has the same glibc arena cap, and leaves no clr-debug-pipe FIFOs in
# /tmp when it is killed, like one the app launches.
start_daemon() {
    local dir="$1" instance="$2"
    local dll="$dir/BeagleTerm.SessionServer.dll" bin="$dir/workspace-server"
    if [ -f "$dll" ]; then
        echo "==> Starting workspace server daemon (framework-dependent, instance $instance)..."
        su -c "BEAGLETERM_INSTANCE=$instance MALLOC_ARENA_MAX=2 DOTNET_EnableDiagnostics_Debugger=0 PSHOME=/opt/microsoft/powershell/7 dotnet $dll --daemon" testuser &
        sleep 1
        echo "==> Workspace server started."
    elif [ -x "$bin" ]; then
        echo "==> Starting workspace server daemon (self-contained, instance $instance)..."
        su -c "BEAGLETERM_INSTANCE=$instance MALLOC_ARENA_MAX=2 DOTNET_EnableDiagnostics_Debugger=0 $bin --daemon" testuser &
        sleep 1
        echo "==> Workspace server started."
    fi
}

# setup.sh copies the payload into the container before its first start (docker cp into a
# created container, so no restart is needed to pick it up). docker cp leaves it owned by
# whoever owned it on the host, and a Windows checkout loses the exec bit; put both right here,
# as root, before anything runs it.
prepare_payload() {
    local dir="$1"
    if [ -f "$dir/BeagleTerm.SessionServer" ]; then
        chmod +x "$dir/BeagleTerm.SessionServer"
        [ -e "$dir/workspace-server" ] || ln -s BeagleTerm.SessionServer "$dir/workspace-server"
    fi
    chown -R testuser:testuser "$dir"
}

started=0
for dir in /home/testuser/.beagle-term /home/testuser/.beagle-term-*; do
    [ -d "$dir" ] || continue
    case "$dir" in *.deploy.lock*) continue ;; esac
    prepare_payload "$dir"
    name="${dir##*/.beagle-term}"
    instance="${name#-}"
    [ -n "$instance" ] || instance=default
    if [ -f "$dir/BeagleTerm.SessionServer.dll" ] || [ -x "$dir/workspace-server" ]; then
        start_daemon "$dir" "$instance"
        started=1
    fi
done
[ "$started" = 1 ] || echo "==> No workspace server found — skipping."

# Start SSH server in foreground
exec /usr/sbin/sshd -D -e
