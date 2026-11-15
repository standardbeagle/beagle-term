#!/bin/bash
# provision-e2e-distro.sh - make a bare Ubuntu rootfs into the dedicated E2E WSL distro.
#
# Run as root INSIDE the E2E distro by scripts/setup-e2e-wsl-distro.ps1; idempotent, so a
# re-run repairs a half-provisioned distro instead of needing it rebuilt.
#
#   provision-e2e-distro.sh <user> <uid> [mock-claude.js] [mock-acp.js]
#
# What goes in is what the WSL specs ask of their host and nothing more:
#   pwsh                 checkWslFixture gates every WSL spec on it
#   dotnet-sdk-10.0      so the FD payload is the one deployed, as on a developer's distro.
#                        The SDK, not the runtime: the deploy probe is `dotnet --version`, which
#                        a runtime-only install cannot answer, so with the runtime alone
#                        ServerDeployment picks SC and the FD path loses its WSL cover.
#   htop rsync git sqlite3 procps   the PTY, drop-upload, git and db specs, and pkill itself
#   nodejs + a `claude` stand-in    the /claude-over-WSL specs (see below)
#   an `opencode` stand-in          acp-wsl.spec (see below)
#
# The user gets an unusual uid on purpose. WSLg mounts one runtime directory per uid
# (/run/user/<uid>) that every distro can see, and the daemon's socket lives under it, so two
# distros whose users share a uid would share a daemon - the E2E run would then be driving,
# and killing, the developer's own. setup-e2e-wsl-distro.ps1 proves the separation afterwards.

set -euo pipefail

E2E_USER="${1:?user name}"
E2E_UID="${2:?uid}"
MOCK_CLAUDE="${3:-}"   # path (in this distro) of tests/playwright/fixtures/mock-claude.js
MOCK_ACP="${4:-}"      # path (in this distro) of tests/BeagleTerm.Tests/Fixtures/mock-acp.js

export DEBIAN_FRONTEND=noninteractive

apt-get update -q
apt-get install -y -q --no-install-recommends \
    ca-certificates curl wget sudo procps psmisc less locales tar gzip \
    htop rsync git sqlite3 dotnet-sdk-10.0 nodejs

if ! command -v pwsh >/dev/null 2>&1; then
    . /etc/os-release
    deb="$(mktemp --suffix=.deb)"
    wget -q -O "$deb" "https://packages.microsoft.com/config/ubuntu/${VERSION_ID}/packages-microsoft-prod.deb"
    dpkg -i "$deb"
    rm -f "$deb"
    apt-get update -q
    apt-get install -y -q --no-install-recommends powershell
fi

locale-gen en_US.UTF-8 >/dev/null

if ! id "$E2E_USER" >/dev/null 2>&1; then
    useradd --create-home --uid "$E2E_UID" --shell /bin/bash "$E2E_USER"
fi
if [ "$(id -u "$E2E_USER")" != "$E2E_UID" ]; then
    echo "FAIL: user $E2E_USER exists with uid $(id -u "$E2E_USER"), expected $E2E_UID" >&2
    exit 1
fi

# A home directory with something IN it. A fresh useradd home holds only dot-files, so `ls` there
# lists nothing — and a session starts in $HOME, where the WSL specs type `ls` and assert a
# rich directory listing (connections.spec). On a developer's own distro the home was never
# empty, which is why moving the suite here turned those assertions red for a reason that has
# nothing to do with the app.
E2E_HOME="$(getent passwd "$E2E_USER" | cut -d: -f6)"
install -d -o "$E2E_USER" -g "$E2E_USER" "$E2E_HOME/projects" "$E2E_HOME/notes"
[ -f "$E2E_HOME/README.txt" ] || {
    echo "BeagleTerm E2E distro. Safe to delete: tman e2e-distro rebuilds it." > "$E2E_HOME/README.txt"
    chown "$E2E_USER:$E2E_USER" "$E2E_HOME/README.txt"
}

# A `claude` installed the way the real one is on a developer's distro: ~/.local/bin, put on PATH
# by ~/.bashrc — the interactive shell's PATH, not the daemon's. That is what made /claude on WSL
# fail with "No such file or directory" (the daemon is started non-interactively), so the stand-in
# goes exactly there and nowhere a non-interactive PATH would find it. It is the repo's
# stream-json mock, copied in (a re-provision refreshes it), run by the distro's own node: the
# Windows-side mock cannot be reached from a WSL-hosted session server.
if [ -n "$MOCK_CLAUDE" ]; then
    install -d -o "$E2E_USER" -g "$E2E_USER" "$E2E_HOME/.local" "$E2E_HOME/.local/bin" \
        "$E2E_HOME/.local/share" "$E2E_HOME/.local/share/beagle-e2e"
    install -m 0644 -o "$E2E_USER" -g "$E2E_USER" "$MOCK_CLAUDE" "$E2E_HOME/.local/share/beagle-e2e/mock-claude.js"
    cat > "$E2E_HOME/.local/bin/claude" <<'EOF'
#!/bin/sh
exec node "$HOME/.local/share/beagle-e2e/mock-claude.js" "$@"
EOF
    chown "$E2E_USER:$E2E_USER" "$E2E_HOME/.local/bin/claude"
    chmod 0755 "$E2E_HOME/.local/bin/claude"
    marker='# beagle-e2e: claude stand-in (interactive PATH only)'
    grep -qF "$marker" "$E2E_HOME/.bashrc" 2>/dev/null || \
        printf '\n%s\nexport PATH="$HOME/.local/bin:$PATH"\n' "$marker" >> "$E2E_HOME/.bashrc"
    chown "$E2E_USER:$E2E_USER" "$E2E_HOME/.bashrc"
fi

# An `opencode` where opencode's installer puts itself: ~/.opencode/bin, on PATH through
# ~/.bashrc only. acp-wsl.spec asserts that `/acp opencode` launches it from a daemon that never
# reads ~/.bashrc (AgentExecutableResolver), and it skipped on every machine without a real
# opencode in this distro. The repo's ACP mock ignores the `acp` argument the registry adds, and
# parses each line with JSON.parse — which, like a real agent, rejects a byte-order mark.
if [ -n "$MOCK_ACP" ]; then
    install -d -o "$E2E_USER" -g "$E2E_USER" "$E2E_HOME/.opencode" "$E2E_HOME/.opencode/bin" \
        "$E2E_HOME/.local" "$E2E_HOME/.local/share" "$E2E_HOME/.local/share/beagle-e2e"
    install -m 0644 -o "$E2E_USER" -g "$E2E_USER" "$MOCK_ACP" "$E2E_HOME/.local/share/beagle-e2e/mock-acp.js"
    cat > "$E2E_HOME/.opencode/bin/opencode" <<'EOF'
#!/bin/sh
exec node "$HOME/.local/share/beagle-e2e/mock-acp.js" "$@"
EOF
    chown "$E2E_USER:$E2E_USER" "$E2E_HOME/.opencode/bin/opencode"
    chmod 0755 "$E2E_HOME/.opencode/bin/opencode"
    marker='# beagle-e2e: opencode stand-in (interactive PATH only)'
    grep -qF "$marker" "$E2E_HOME/.bashrc" 2>/dev/null || \
        printf '\n%s\nexport PATH="$HOME/.opencode/bin:$PATH"\n' "$marker" >> "$E2E_HOME/.bashrc"
    chown "$E2E_USER:$E2E_USER" "$E2E_HOME/.bashrc"
fi

# A personal alias the way a developer writes one: in ~/.bashrc, for a program on the interactive
# PATH only. `cdsp` (alias for `claude --dangerously-skip-permissions`) was "not found on the
# host's PATH" on every host with no ~/.psbashrc, because ps-bash read aliases from that file
# alone. alias-pty-routing.spec types `bt-cdsp` and expects the program, its TTY and its pinned
# flag. bt-argv waits for a line so the terminal is still there to be read.
install -d -o "$E2E_USER" -g "$E2E_USER" "$E2E_HOME/.local" "$E2E_HOME/.local/bin"
cat > "$E2E_HOME/.local/bin/bt-argv" <<'EOF'
#!/bin/sh
[ -t 0 ] && echo "TTY:true" || echo "TTY:false"
for a in "$@"; do printf 'ARGV:%s\n' "$a"; done
read -r _
EOF
chown "$E2E_USER:$E2E_USER" "$E2E_HOME/.local/bin/bt-argv"
chmod 0755 "$E2E_HOME/.local/bin/bt-argv"
marker='# beagle-e2e: bashrc alias (bt-cdsp)'
grep -qF "$marker" "$E2E_HOME/.bashrc" 2>/dev/null || \
    printf '\n%s\nexport PATH="$HOME/.local/bin:$PATH"\nalias bt-cdsp='"'"'bt-argv --dangerously-skip-permissions'"'"'\n' \
        "$marker" >> "$E2E_HOME/.bashrc"
chown "$E2E_USER:$E2E_USER" "$E2E_HOME/.bashrc"

echo "$E2E_USER ALL=(ALL) NOPASSWD:ALL" > "/etc/sudoers.d/$E2E_USER"
chmod 0440 "/etc/sudoers.d/$E2E_USER"

# No systemd: nothing here needs it, and a distro without it costs less of the VM's memory.
cat > /etc/wsl.conf <<EOF
[user]
default=$E2E_USER

[boot]
systemd=false
EOF

apt-get clean
rm -rf /var/lib/apt/lists/*

echo "OK: provisioned for $E2E_USER (uid $E2E_UID): $(pwsh --version), dotnet $(dotnet --version)"
