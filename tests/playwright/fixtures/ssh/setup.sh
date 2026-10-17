#!/usr/bin/env bash
# SSH fixture setup script - builds and starts ALL Docker SSH fixture containers.
# Generates test keys if missing, deploys workspace server where needed,
# and writes isolated SSH client state under tests/playwright/.ssh-test-state.
#
# Containers:
#   beagleterm-ssh-fixture    (port 2232) — RSA key auth, workspace server (FD)  [2232, not 2222: avoids host portproxy squatting 2222]
#   beagleterm-ssh-password   (port 2223) — password-only auth, workspace server (FD)
#   beagleterm-ssh-multiauth  (port 2224) — key + password, workspace server (FD)
#   beagleterm-ssh-noserver   (port 2225) — RSA key auth, NO workspace server
#   beagleterm-ssh-ed25519    (port 2226) — ED25519 key, workspace server (FD)
#   beagleterm-ssh-ecdsa      (port 2227) — ECDSA key, workspace server (FD)
#   beagleterm-ssh-passphrase (port 2228) — passphrase RSA key, workspace server (FD)
#   beagleterm-ssh-nodotnet   (port 2229) — RSA key auth, NO .NET, workspace server (SC)
#
# On Windows (Git Bash / MSYS), delegates Docker commands to WSL.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../../../.." && pwd)"

IS_WINDOWS=false
if [[ "$(uname -s)" == MINGW* || "$(uname -s)" == MSYS* ]]; then
    IS_WINDOWS=true
fi

compose() {
    if $IS_WINDOWS; then
        local wsl_dir="/mnt${SCRIPT_DIR}"
        wsl -e bash -c "cd $wsl_dir && docker compose $*"
    else
        docker compose -f "$SCRIPT_DIR/docker-compose.yml" "$@"
    fi
}

docker_cmd() {
    if $IS_WINDOWS; then
        wsl docker "$@"
    else
        docker "$@"
    fi
}

# ── Artifact selection ───────────────────────────────────────────────────
# Pick the NEWEST candidate, not the first one that exists. The old first-hit-wins
# order put `publish/` ahead of the build output, so a months-old publish/ silently
# won over a server built minutes ago — the containers ran stale code and any E2E
# failure got misattributed to whatever the GUI changed that day.
#
# Args: <marker-file-relative-to-candidate> <candidate-dir>...
# Echoes the winning directory (empty if none contain the marker).
pick_newest_dir() {
    local marker="$1"; shift
    local best="" best_mtime=0
    for candidate in "$@"; do
        [ -f "$candidate/$marker" ] || continue
        local mtime
        mtime=$(stat -c %Y "$candidate/$marker" 2>/dev/null || stat -f %m "$candidate/$marker" 2>/dev/null || echo 0)
        if [ "$mtime" -gt "$best_mtime" ]; then
            best="$candidate"; best_mtime="$mtime"
        fi
    done
    echo "$best"
}

# Refuse to deploy a server binary older than the SOURCES it was built from. Silently
# shipping stale code to the fixtures is worse than not running: the suite goes green
# (or red) against code that is not the code under test.
#
# Compare against source mtimes, NOT the last commit timestamp — you build, then commit,
# so a perfectly current artifact is always a little OLDER than the commit that contains
# it, and a commit-based gate rejects every honest build. These are the same four projects
# BeagleTerm.csproj lists as SessionServerPublishInput, so this mirrors the incrementality
# MSBuild already applies; keep the two lists in step.
# Escape hatch for deliberate old-binary testing: BEAGLE_ALLOW_STALE_FIXTURE=1
assert_fresh() {
    local label="$1" dir="$2" marker="$3"
    [ -n "$dir" ] || return 0
    local newest_src artifact_mtime newest_src_file
    # sed, not head: under pipefail a head that exits after one line SIGPIPEs sort once its output
    # passes the pipe buffer, and set -e then ended the whole setup with 141 — on source-tree size.
    # find's own -printf, not `xargs stat`: over /mnt/c (9p) a stat process per batch measured 14s
    # for this scan and 5s for the payload one below; -printf reads what find already fetched,
    # 1.8s and 0.3s. %T@ is fractional; the integer part is what the comparison uses.
    newest_src_file=$(find \
        "$REPO_ROOT/src/BeagleTerm.SessionServer" \
        "$REPO_ROOT/src/BeagleTerm.Capabilities" \
        "$REPO_ROOT/src/BeagleTerm.Core" \
        "$REPO_ROOT/src/BeagleTerm.Services" \
        \( -name bin -o -name obj \) -prune -o \
        \( -name '*.cs' -o -name '*.csproj' \) -printf '%T@ %p\n' 2>/dev/null \
        | sort -rn | sed -n 1p)
    newest_src=${newest_src_file%% *}
    newest_src=${newest_src%%.*}
    : "${newest_src:=0}"
    # The NEWEST file in the payload, not the marker alone. A publish leaves an unchanged
    # assembly's timestamp alone, so after a change to BeagleTerm.Core only, a freshly republished
    # payload has a new BeagleTerm.Core.dll beside a SessionServer.dll that is hours old — and
    # judging by the marker called every such payload STALE, for the one kind of change (a shared
    # library) most likely to matter on the remote side.
    artifact_mtime=$(find "$dir" -maxdepth 1 -type f -printf '%T@\n' 2>/dev/null \
        | sort -rn | sed -n 1p)
    artifact_mtime=${artifact_mtime%%.*}
    : "${artifact_mtime:=$(stat -f %m "$dir/$marker" 2>/dev/null || echo 0)}"
    if [ "$newest_src" -gt 0 ] && [ "$artifact_mtime" -lt "$newest_src" ]; then
        echo "    ERROR: $label build is STALE." >&2
        echo "           $dir/$marker" >&2
        echo "           built:       $(date -d "@$artifact_mtime" 2>/dev/null || date -r "$artifact_mtime" 2>/dev/null)" >&2
        echo "           newest source: ${newest_src_file#* }" >&2
        echo "                          $(date -d "@$newest_src" 2>/dev/null || date -r "$newest_src" 2>/dev/null)" >&2
        echo "           Rebuild before running E2E, or the suite tests code you did not write." >&2
        echo "           Set BEAGLE_ALLOW_STALE_FIXTURE=1 to override deliberately." >&2
        if [ "${BEAGLE_ALLOW_STALE_FIXTURE:-0}" != "1" ]; then
            exit 1
        fi
        echo "    (BEAGLE_ALLOW_STALE_FIXTURE=1 set — continuing with the stale build.)" >&2
    fi
}

# ── Generate test keys if missing ────────────────────────────────────────
echo "==> Checking test SSH keys..."
cd "$SCRIPT_DIR"

generate_key() {
    local file="$1" type="$2" bits="$3" passphrase="$4" comment="$5"
    if [ ! -f "$file" ]; then
        echo "    Generating $comment ($type)..."
        if [ -n "$bits" ]; then
            ssh-keygen -t "$type" -b "$bits" -f "$file" -N "$passphrase" -C "$comment" -q
        else
            ssh-keygen -t "$type" -f "$file" -N "$passphrase" -C "$comment" -q
        fi
    fi
}

generate_key test_key rsa 4096 "" "beagle-test-rsa"
generate_key test_key_ed25519 ed25519 "" "" "beagle-test-ed25519"
generate_key test_key_ecdsa ecdsa 384 "" "beagle-test-ecdsa"
generate_key test_key_passphrase rsa 4096 "testphrase" "beagle-test-passphrase"
echo "==> All test keys present."

# ── Build and start all containers ───────────────────────────────────────
# Skipped when nothing that defines the images changed since the last successful build AND every
# container is running. Every playwright process runs this setup (global-setup, so each
# `tman e2e1`), and `compose build` costs ~27s with every layer cached — most of it buildkit
# loading its bake definitions — before a single test runs. The stamp covers every file in this
# directory (Dockerfile, compose file, entrypoint, keys, this script), so any edit rebuilds; it is
# written only after `up` succeeds. BEAGLE_FIXTURE_REBUILD=1 forces the build.
CONTAINERS=(
    "beagleterm-ssh-fixture:2232"
    "beagleterm-ssh-password:2223"
    "beagleterm-ssh-multiauth:2224"
    "beagleterm-ssh-noserver:2225"
    "beagleterm-ssh-ed25519:2226"
    "beagleterm-ssh-ecdsa:2227"
    "beagleterm-ssh-passphrase:2228"
    "beagleterm-ssh-nodotnet:2229"
)

COMPOSE_STAMP_FILE="$SCRIPT_DIR/../../.ssh-test-state/compose-build.stamp"
compose_stamp=$(cd "$SCRIPT_DIR" && find . -maxdepth 1 -type f -printf '%P %s %T@\n' | LC_ALL=C sort | sha256sum | cut -d' ' -f1)
all_running=true
running_names=$(docker_cmd ps --filter status=running --format '{{.Names}}' 2>/dev/null || true)
for entry in "${CONTAINERS[@]}"; do
    grep -qx "${entry%%:*}" <<<"$running_names" || { all_running=false; break; }
done
if [ "${BEAGLE_FIXTURE_REBUILD:-0}" != "1" ] && $all_running \
    && [ "$(cat "$COMPOSE_STAMP_FILE" 2>/dev/null)" = "$compose_stamp" ]; then
    echo "==> SSH fixture containers are up and their definitions are unchanged; not rebuilding."
else
    echo "==> Building SSH fixture containers..."
    compose build

    echo "==> Starting SSH fixture containers..."
    compose up -d
    mkdir -p "$(dirname "$COMPOSE_STAMP_FILE")"
    echo "$compose_stamp" > "$COMPOSE_STAMP_FILE"
fi

echo "==> Waiting for SSH servers to be ready..."
for entry in "${CONTAINERS[@]}"; do
    name="${entry%%:*}"
    port="${entry##*:}"
    for i in {1..30}; do
        if $IS_WINDOWS; then
            if wsl -e bash -c "timeout 2 bash -c 'echo > /dev/tcp/localhost/$port'" 2>/dev/null; then
                echo "    $name (port $port) ready"
                break
            fi
        else
            if timeout 2 bash -c "echo > /dev/tcp/localhost/$port" 2>/dev/null; then
                echo "    $name (port $port) ready"
                break
            fi
        fi
        if [ "$i" -eq 30 ]; then
            echo "    WARNING: $name (port $port) not ready after 30s"
        fi
        sleep 1
    done
done

# ── Deploy workspace server to all containers except ssh-noserver ────────
SERVER_DIR="$(pick_newest_dir "BeagleTerm.SessionServer.dll" \
    "$REPO_ROOT/build/BeagleTerm.SessionServer/linux-x64-fd" \
    "$REPO_ROOT/publish/session-server/linux-x64-fd" \
    "$REPO_ROOT/src/BeagleTerm/bin/Debug/net10.0/session-server/linux-x64-fd")"
if [ -n "$SERVER_DIR" ]; then
    echo "==> FD server: $SERVER_DIR"
    assert_fresh "FD (framework-dependent)" "$SERVER_DIR" "BeagleTerm.SessionServer.dll"
fi

# Where the payload goes in each container: the E2E backend's install directory. Remote session
# servers are scoped by instance (RemoteHostLayout) and every E2E backend runs as `e2e`, so it
# deploys into, reads its version marker from and starts its daemon out of ~/.beagle-term-e2e —
# a payload in the default ~/.beagle-term would never be looked at. Keep in step with
# tests/playwright/fixtures/remote-layout.ts and entrypoint.sh.
E2E_SERVER_DIR=/home/testuser/.beagle-term-e2e

# Containers that get the workspace server
WORKSPACE_CONTAINERS=(
    "beagleterm-ssh-fixture"
    "beagleterm-ssh-password"
    "beagleterm-ssh-multiauth"
    "beagleterm-ssh-ed25519"
    "beagleterm-ssh-ecdsa"
    "beagleterm-ssh-passphrase"
)

# One command line where docker lives (WSL, from Git Bash). A string rather than argv: MSYS
# rewrites a /mnt/... argument to a native wsl.exe into a Windows path.
on_docker_host() {
    if $IS_WINDOWS; then wsl -e bash -c "$1"; else bash -c "$1"; fi
}

# A payload directory as one hash: relative path, size and mtime of every file. Memoized: six
# containers share the FD payload, and each walk is a full listing of it over /mnt/c. Sets
# PAYLOAD_STAMP rather than echoing it: a $(...) caller would memoize into a subshell.
declare -A PAYLOAD_STAMPS=()
payload_stamp() {
    if [ -z "${PAYLOAD_STAMPS[$1]:-}" ]; then
        PAYLOAD_STAMPS[$1]=$(cd "$1" && find . -type f -printf '%P %s %T@\n' | LC_ALL=C sort | sha256sum | cut -d' ' -f1)
    fi
    PAYLOAD_STAMP=${PAYLOAD_STAMPS[$1]}
}

# deploy_payload <container> <payload dir> <fixup run in the install dir>
# Returns 1 when the container already holds this exact payload. Every playwright process runs
# this setup (global-setup, so each `tman e2e1`), and an unconditional redeploy restarted all
# seven containers each time — ~10s apiece, and under whatever connections the backend held,
# which is why a targeted run needed a backend restart before it. The stamp is written last, so
# an interrupted deploy has none and is redone; a recreated container starts without one.
# BEAGLE_FIXTURE_REDEPLOY=1 forces the deploy. Each step checks itself: `set -e` does not
# apply inside a function called as an `if` condition.
deploy_payload() {
    local container="$1" dir="$2" fixup="$3" src="$2" stamp current
    if $IS_WINDOWS; then src="/mnt${dir}"; fi
    payload_stamp "$dir"; stamp=$PAYLOAD_STAMP
    current=$(on_docker_host "docker exec $container cat $E2E_SERVER_DIR/.fixture-stamp 2>/dev/null" || true)
    if [ "${BEAGLE_FIXTURE_REDEPLOY:-0}" != "1" ] && [ "$current" = "$stamp" ]; then
        echo "    $container already runs this payload; not redeploying"
        return 1
    fi
    echo "    Deploying to $container..."
    on_docker_host "docker exec $container pkill -f 'workspace-server\|SessionServer' 2>/dev/null || true"
    on_docker_host "docker exec $container rm -rf $E2E_SERVER_DIR" \
        && on_docker_host "docker cp '$src' $container:$E2E_SERVER_DIR" \
        && on_docker_host "docker exec $container bash -c 'cd $E2E_SERVER_DIR && $fixup && echo $stamp > .fixture-stamp'" \
        && on_docker_host "docker exec $container chown -R testuser:testuser $E2E_SERVER_DIR" \
        && on_docker_host "docker restart $container" \
        || { echo "    ERROR: deploying to $container failed" >&2; exit 1; }
    return 0
}

if [ -n "$SERVER_DIR" ]; then
    echo "==> Deploying workspace server (framework-dependent) to fixture containers..."
    deployed=0
    for container in "${WORKSPACE_CONTAINERS[@]}"; do
        if deploy_payload "$container" "$SERVER_DIR" \
            'if [ -f BeagleTerm.SessionServer ] && [ ! -f workspace-server ]; then ln -s BeagleTerm.SessionServer workspace-server; fi'; then
            deployed=$((deployed + 1))
        fi
    done
    if [ "$deployed" -gt 0 ]; then
        echo "==> Waiting for containers to restart..."
        sleep 5
    fi
    echo "==> Workspace server deployed to $deployed of ${#WORKSPACE_CONTAINERS[@]} containers."
else
    echo "==> No workspace server directory found (need linux-x64-fd build)."
    echo "==> Run './scripts/dev-build.ps1' or './scripts/build.sh' first."
    echo "==> workspace:// session tests will be skipped."
fi

# ── Deploy SC (self-contained) binary to no-dotnet container ─────────────
SC_SERVER_DIR="$(pick_newest_dir "BeagleTerm.SessionServer" \
    "$REPO_ROOT/build/BeagleTerm.SessionServer/linux-x64" \
    "$REPO_ROOT/publish/session-server/linux-x64" \
    "$REPO_ROOT/src/BeagleTerm/bin/Debug/net10.0/session-server/linux-x64")"
if [ -n "$SC_SERVER_DIR" ]; then
    echo "==> SC server: $SC_SERVER_DIR"
    assert_fresh "SC (self-contained)" "$SC_SERVER_DIR" "BeagleTerm.SessionServer"
fi

if [ -n "$SC_SERVER_DIR" ]; then
    echo "==> Deploying workspace server (self-contained) to beagleterm-ssh-nodotnet..."
    if deploy_payload beagleterm-ssh-nodotnet "$SC_SERVER_DIR" \
        'chmod +x BeagleTerm.SessionServer && if [ ! -f workspace-server ]; then ln -s BeagleTerm.SessionServer workspace-server; fi'; then
        sleep 3
        echo "==> SC workspace server deployed to beagleterm-ssh-nodotnet."
    fi
else
    echo "==> No SC server binary found (need linux-x64 self-contained build)."
    echo "==> Run 'dotnet publish -r linux-x64 --self-contained true' first."
    echo "==> No-dotnet workspace:// session tests will be skipped."
fi

# ── Install SSH config entries ───────────────────────────────────────────
SSH_STATE_DIR="$SCRIPT_DIR/../../.ssh-test-state"
SSH_CONFIG_POSIX="$SSH_STATE_DIR/config.posix"
SSH_CONFIG_WINDOWS="$SSH_STATE_DIR/config.windows"
KNOWN_HOSTS="$SSH_STATE_DIR/known_hosts"
MARKER_BEGIN="# BEGIN beagle-term-test-fixture"
MARKER_END="# END beagle-term-test-fixture"

mkdir -p "$SSH_STATE_DIR"
chmod 700 "$SSH_STATE_DIR"

# Resolve key paths (needs native OS path on Windows, not Git Bash /c/...)
windows_path() {
    local path="$1"
    if command -v cygpath >/dev/null 2>&1; then
        cygpath -w "$path"
    elif command -v wslpath >/dev/null 2>&1; then
        wslpath -w "$path"
    else
        echo "$path"
    fi
}

RSA_KEY_POSIX="$SCRIPT_DIR/test_key"
ED25519_KEY_POSIX="$SCRIPT_DIR/test_key_ed25519"
ECDSA_KEY_POSIX="$SCRIPT_DIR/test_key_ecdsa"
PASSPHRASE_KEY_POSIX="$SCRIPT_DIR/test_key_passphrase"
RSA_KEY_WINDOWS="$(windows_path "$RSA_KEY_POSIX")"
ED25519_KEY_WINDOWS="$(windows_path "$ED25519_KEY_POSIX")"
ECDSA_KEY_WINDOWS="$(windows_path "$ECDSA_KEY_POSIX")"
PASSPHRASE_KEY_WINDOWS="$(windows_path "$PASSPHRASE_KEY_POSIX")"

write_ssh_config_block() {
    local config_file="$1"
    local rsa_key="$2"
    local ed25519_key="$3"
    local ecdsa_key="$4"
    local passphrase_key="$5"
    local config_known_hosts="$6"

    mkdir -p "$(dirname "$config_file")"
    chmod 700 "$(dirname "$config_file")" 2>/dev/null || true

    # Remove any stale entry first
    if [ -f "$config_file" ]; then
        sed -i "/$MARKER_BEGIN/,/$MARKER_END/d" "$config_file"
    fi

    # Ensure a blank line before our block
    echo "" >> "$config_file"
    cat >> "$config_file" <<EOF
$MARKER_BEGIN
# Match exec, which Tmds.Ssh cannot parse and BeagleTerm evaluates itself (SshConfigPreprocessor):
# a real fleet config routes with it, and one such line used to fail EVERY ssh connect. Every
# fixture connect passes through both stanzas: the false one would send it to port 1, the true
# one changes nothing. "exit N" runs the same under cmd.exe (Windows) and /bin/sh. originalhost
# is 127.0.0.1 because the app resolves the fixture alias before the connect.
Match originalhost 127.0.0.1 exec "exit 1"
  Port 1
Match originalhost 127.0.0.1 exec "exit 0"
  ServerAliveInterval 15

# RSA key auth (primary fixture)
Host beagle-test-ssh
  HostKeyAlias beagle-test-ssh
  HostName 127.0.0.1
  Port 2232
  User testuser
  IdentityFile $rsa_key
  StrictHostKeyChecking no
  UserKnownHostsFile $config_known_hosts

# Password-only auth (use sshpass or PasswordProvider)
Host beagle-test-ssh-password
  HostKeyAlias beagle-test-ssh-password
  HostName 127.0.0.1
  Port 2223
  User testuser
  PreferredAuthentications password
  PubkeyAuthentication no
  StrictHostKeyChecking no
  UserKnownHostsFile $config_known_hosts

# Both key + password auth
Host beagle-test-ssh-multiauth
  HostKeyAlias beagle-test-ssh-multiauth
  HostName 127.0.0.1
  Port 2224
  User testuser
  IdentityFile $rsa_key
  StrictHostKeyChecking no
  UserKnownHostsFile $config_known_hosts

# Key auth, no workspace server
Host beagle-test-ssh-noserver
  HostKeyAlias beagle-test-ssh-noserver
  HostName 127.0.0.1
  Port 2225
  User testuser
  IdentityFile $rsa_key
  StrictHostKeyChecking no
  UserKnownHostsFile $config_known_hosts

# ED25519 key auth
Host beagle-test-ssh-ed25519
  HostKeyAlias beagle-test-ssh-ed25519
  HostName 127.0.0.1
  Port 2226
  User testuser
  IdentityFile $ed25519_key
  StrictHostKeyChecking no
  UserKnownHostsFile $config_known_hosts

# ECDSA key auth
Host beagle-test-ssh-ecdsa
  HostKeyAlias beagle-test-ssh-ecdsa
  HostName 127.0.0.1
  Port 2227
  User testuser
  IdentityFile $ecdsa_key
  StrictHostKeyChecking no
  UserKnownHostsFile $config_known_hosts

# Passphrase-protected key (passphrase: testphrase)
Host beagle-test-ssh-passphrase
  HostKeyAlias beagle-test-ssh-passphrase
  HostName 127.0.0.1
  Port 2228
  User testuser
  IdentityFile $passphrase_key
  StrictHostKeyChecking no
  UserKnownHostsFile $config_known_hosts

# RSA key auth, no .NET runtime (self-contained binary deployment)
Host beagle-test-ssh-nodotnet
  HostKeyAlias beagle-test-ssh-nodotnet
  HostName 127.0.0.1
  Port 2229
  User testuser
  IdentityFile $rsa_key
  StrictHostKeyChecking no
  UserKnownHostsFile $config_known_hosts
$MARKER_END
EOF
    chmod 600 "$config_file" 2>/dev/null || true
}

write_ssh_config_block "$SSH_CONFIG_POSIX" \
    "$RSA_KEY_POSIX" "$ED25519_KEY_POSIX" "$ECDSA_KEY_POSIX" "$PASSPHRASE_KEY_POSIX" \
    "$KNOWN_HOSTS"
write_ssh_config_block "$SSH_CONFIG_WINDOWS" \
    "$RSA_KEY_WINDOWS" "$ED25519_KEY_WINDOWS" "$ECDSA_KEY_WINDOWS" "$PASSPHRASE_KEY_WINDOWS" \
    "$(windows_path "$KNOWN_HOSTS")"

# Pin every fixture to the deterministic container host key, keyed by its HostKeyAlias
# rather than by [127.0.0.1]:port.
#
# Every fixture is 127.0.0.1 on a different port — the same address space a developer's own
# tunnels and port-forwards live in. Keyed by ip:port a fixture entry is indistinguishable from
# a real one, and they collide: a developer's ~/.ssh/known_hosts was found holding 17 fixture
# entries, with :2223, :2225, :2226 and :2227 each appearing three times, one per container
# rebuild. Under accept-new a CHANGED key is a hard refusal, so those stale duplicates refused
# every SSH connection the app made — and regenerating THIS file could never fix it, because the
# conflicting entries were in the other one.
#
# HostKeyAlias moves the lookup into a namespace nothing else uses, so a beagle-test-ssh entry
# cannot collide with a real [127.0.0.1]:2232 host in either direction, whichever file it lands in.
HOST_PUBLIC_KEY="$(cut -d' ' -f1-2 "$SCRIPT_DIR/ssh_host_ed25519_key.pub")"
: > "$KNOWN_HOSTS"
for host_alias in beagle-test-ssh beagle-test-ssh-password beagle-test-ssh-multiauth                   beagle-test-ssh-noserver beagle-test-ssh-ed25519 beagle-test-ssh-ecdsa                   beagle-test-ssh-passphrase beagle-test-ssh-nodotnet; do
    printf '%s %s
' "$host_alias" "$HOST_PUBLIC_KEY" >> "$KNOWN_HOSTS"
done
chmod 600 "$KNOWN_HOSTS"

echo ""
echo "==> Isolated SSH test state written (no user/system SSH files touched):"
echo "    POSIX config:   $SSH_CONFIG_POSIX"
echo "    Windows config: $SSH_CONFIG_WINDOWS"
echo "    known_hosts: $KNOWN_HOSTS"
echo "    beagle-test-ssh           → :2232 (RSA key, workspace server FD)"
echo "    beagle-test-ssh-password  → :2223 (password: testpass, workspace server FD)"
echo "    beagle-test-ssh-multiauth → :2224 (RSA key + password, workspace server FD)"
echo "    beagle-test-ssh-noserver  → :2225 (RSA key, no workspace server)"
echo "    beagle-test-ssh-ed25519   → :2226 (ED25519 key, workspace server FD)"
echo "    beagle-test-ssh-ecdsa     → :2227 (ECDSA key, workspace server FD)"
echo "    beagle-test-ssh-passphrase→ :2228 (passphrase key: testphrase, workspace server FD)"
echo "    beagle-test-ssh-nodotnet  → :2229 (RSA key, no .NET, workspace server SC)"
echo ""
echo "==> Test connections:"
echo "    Windows: ssh -F \"$SSH_CONFIG_WINDOWS\" beagle-test-ssh"
echo "    POSIX:   ssh -F \"$SSH_CONFIG_POSIX\" beagle-test-ssh"
