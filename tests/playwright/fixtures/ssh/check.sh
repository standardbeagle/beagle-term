#!/usr/bin/env bash
# Check if SSH fixture containers are running and accessible.
# On Windows (Git Bash / MSYS), uses WSL for Docker and port checks.

if [[ "$(uname -s)" == MINGW* || "$(uname -s)" == MSYS* || "$(uname -o 2>/dev/null)" == "Msys" ]]; then
    IS_WINDOWS=true
else
    IS_WINDOWS=false
fi

# Get running container names once
if $IS_WINDOWS; then
    RUNNING_CONTAINERS=$(wsl docker ps --format "{{.Names}}" 2>/dev/null || true)
else
    RUNNING_CONTAINERS=$(docker ps --format "{{.Names}}" 2>/dev/null || true)
fi

check_port() {
    local port=$1
    if $IS_WINDOWS; then
        wsl bash -c "timeout 2 bash -c 'echo > /dev/tcp/localhost/$port'" 2>/dev/null
    else
        timeout 2 bash -c "echo > /dev/tcp/localhost/$port" 2>/dev/null
    fi
}

CONTAINERS=(
    "beagleterm-ssh-fixture:2232:RSA key"
    "beagleterm-ssh-password:2223:password"
    "beagleterm-ssh-multiauth:2224:key+password"
    "beagleterm-ssh-noserver:2225:key (no server)"
    "beagleterm-ssh-ed25519:2226:ED25519"
    "beagleterm-ssh-ecdsa:2227:ECDSA"
    "beagleterm-ssh-passphrase:2228:passphrase key"
    "beagleterm-ssh-nodotnet:2229:RSA key (no .NET, SC binary)"
    "beagleterm-ssh-stock:2230:RSA key (stock Ubuntu 26.04, no server)"
    "beagleterm-ssh-away:2231:RSA key (taken off the network by one spec)"
    "beagleterm-ssh-mosh:2233:RSA key (stock mosh-server)"
)

running=0
total=${#CONTAINERS[@]}

for entry in "${CONTAINERS[@]}"; do
    IFS=: read -r name port desc <<< "$entry"

    # Check if container is running
    if ! echo "$RUNNING_CONTAINERS" | grep -q "^${name}$"; then
        echo "  STOPPED  $name (:$port) — $desc"
        continue
    fi

    # Check if SSH port is accessible
    if check_port "$port"; then
        echo "  READY    $name (:$port) — $desc"
        ((running++)) || true
    else
        echo "  PORT ERR $name (:$port) — $desc"
    fi
done

echo ""
echo "$running/$total SSH fixture containers ready"

if [ "$running" -eq 0 ]; then
    exit 1
fi
exit 0
