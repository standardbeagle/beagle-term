# SSH test fixture container with PowerShell Core and .NET runtime.
# Supports multiple auth configurations via build args.
FROM ubuntu:22.04

# Build args for auth configuration
ARG AUTH_MODE=keyauth
# AUTH_MODE: keyauth | password | multiauth | ed25519 | ecdsa | passphrase
# keyauth    = RSA key only, password disabled
# password   = password only, pubkey disabled
# multiauth  = both key + password enabled
# ed25519    = ED25519 key only
# ecdsa      = ECDSA key only
# passphrase = passphrase-protected RSA key only

ARG INSTALL_WORKSPACE_SERVER=false
# Set true to pre-install the workspace server directory

ARG INSTALL_DOTNET=true
# Set false to skip .NET runtime install (for testing SC/self-contained binary path)

# Avoid prompts from apt
ENV DEBIAN_FRONTEND=noninteractive

# Install OpenSSH server, PowerShell Core, and dependencies
RUN apt-get update && apt-get install -y \
    openssh-server \
    wget \
    curl \
    git \
    sudo \
    htop \
    python3 \
    sqlite3 \
    && rm -rf /var/lib/apt/lists/*

# Install PowerShell Core
RUN wget -q https://packages.microsoft.com/config/ubuntu/22.04/packages-microsoft-prod.deb -O /tmp/packages-microsoft-prod.deb \
    && dpkg -i /tmp/packages-microsoft-prod.deb \
    && apt-get update \
    && apt-get install -y powershell \
    && rm -rf /var/lib/apt/lists/* /tmp/packages-microsoft-prod.deb

# Install .NET 10 runtime via install script (skipped when INSTALL_DOTNET=false)
RUN if [ "$INSTALL_DOTNET" = "true" ]; then \
    curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh \
    && chmod +x /tmp/dotnet-install.sh \
    && /tmp/dotnet-install.sh --channel 10.0 --runtime dotnet --install-dir /usr/share/dotnet \
    && ln -sf /usr/share/dotnet/dotnet /usr/local/bin/dotnet \
    && rm /tmp/dotnet-install.sh; \
fi

# Create test user with password
RUN useradd -m -s /bin/bash testuser \
    && echo 'testuser:testpass' | chpasswd \
    && echo 'testuser ALL=(ALL) NOPASSWD:ALL' >> /etc/sudoers

# Create a second test user for multi-user tests
RUN useradd -m -s /bin/bash testuser2 \
    && echo 'testuser2:testpass2' | chpasswd

# ── SSH configuration based on AUTH_MODE ─────────────────────────────────

# Base sshd config: enable both by default, then restrict per mode
RUN sed -i 's/#PubkeyAuthentication yes/PubkeyAuthentication yes/' /etc/ssh/sshd_config \
    && sed -i 's/#PasswordAuthentication yes/PasswordAuthentication yes/' /etc/ssh/sshd_config \
    && sed -i 's/PasswordAuthentication no/PasswordAuthentication yes/' /etc/ssh/sshd_config

# PowerShell remoting over SSH (psremote://…?transport=ssh): sshd hands the `powershell`
# subsystem to pwsh in server mode. pwsh is installed above, so every fixture can serve it.
RUN printf '\nSubsystem powershell /usr/bin/pwsh -sshs -nologo\n' >> /etc/ssh/sshd_config

# Copy all available public keys (conditional install per auth mode below)
COPY test_key.pub /tmp/test_key_rsa.pub
COPY test_key_ed25519.pub /tmp/test_key_ed25519.pub
COPY test_key_ecdsa.pub /tmp/test_key_ecdsa.pub
COPY test_key_passphrase.pub /tmp/test_key_passphrase.pub

# Install the deterministic, fixture-only server host key. It is deliberately
# repository-owned so rebuilding containers never rotates trust unexpectedly.
RUN rm -f /etc/ssh/ssh_host_* \
    && sed -i 's/^[[:space:]]*HostKey[[:space:]]/# &/' /etc/ssh/sshd_config
COPY ssh_host_ed25519_key /etc/ssh/ssh_host_ed25519_key
COPY ssh_host_ed25519_key.pub /etc/ssh/ssh_host_ed25519_key.pub
RUN chmod 600 /etc/ssh/ssh_host_ed25519_key \
    && chmod 644 /etc/ssh/ssh_host_ed25519_key.pub \
    && printf '\nHostKey /etc/ssh/ssh_host_ed25519_key\n' >> /etc/ssh/sshd_config

# Apply auth mode restrictions + install correct authorized_keys
RUN mkdir -p /home/testuser/.ssh && chmod 700 /home/testuser/.ssh \
    && if [ "$AUTH_MODE" = "keyauth" ]; then \
        # RSA key only, disable password
        cat /tmp/test_key_rsa.pub >> /home/testuser/.ssh/authorized_keys; \
        sed -i 's/PasswordAuthentication yes/PasswordAuthentication no/' /etc/ssh/sshd_config; \
    elif [ "$AUTH_MODE" = "password" ]; then \
        # Password only, disable pubkey
        sed -i 's/PubkeyAuthentication yes/PubkeyAuthentication no/' /etc/ssh/sshd_config; \
    elif [ "$AUTH_MODE" = "multiauth" ]; then \
        # Both key + password
        cat /tmp/test_key_rsa.pub >> /home/testuser/.ssh/authorized_keys; \
    elif [ "$AUTH_MODE" = "ed25519" ]; then \
        # ED25519 key only, disable password
        cat /tmp/test_key_ed25519.pub >> /home/testuser/.ssh/authorized_keys; \
        sed -i 's/PasswordAuthentication yes/PasswordAuthentication no/' /etc/ssh/sshd_config; \
    elif [ "$AUTH_MODE" = "ecdsa" ]; then \
        # ECDSA key only, disable password
        cat /tmp/test_key_ecdsa.pub >> /home/testuser/.ssh/authorized_keys; \
        sed -i 's/PasswordAuthentication yes/PasswordAuthentication no/' /etc/ssh/sshd_config; \
    elif [ "$AUTH_MODE" = "passphrase" ]; then \
        # Passphrase-protected key only, disable password
        cat /tmp/test_key_passphrase.pub >> /home/testuser/.ssh/authorized_keys; \
        sed -i 's/PasswordAuthentication yes/PasswordAuthentication no/' /etc/ssh/sshd_config; \
    fi \
    && if [ -f /home/testuser/.ssh/authorized_keys ]; then \
        chmod 600 /home/testuser/.ssh/authorized_keys; \
    fi \
    && chown -R testuser:testuser /home/testuser/.ssh \
    && rm -f /tmp/test_key_*.pub

# Create SSH run directory and workspace server directory
RUN mkdir -p /var/run/sshd \
    && mkdir -p /home/testuser/.beagle-term-e2e \
    && chown testuser:testuser /home/testuser/.beagle-term-e2e

# Set up test filesystem with edge cases
COPY setup-filesystem.sh /tmp/setup-filesystem.sh
RUN chmod +x /tmp/setup-filesystem.sh && /tmp/setup-filesystem.sh && rm /tmp/setup-filesystem.sh

# Mock ACP agent, so the /acp remote path can be verified as a working SESSION rather than
# only as a failure that reports itself. The agent has to exist on the REMOTE host: that is
# where the session server runs it. Python because this image has no node.
COPY mock-acp.py /usr/local/bin/mock-acp.py
RUN chmod +x /usr/local/bin/mock-acp.py

# Mock Claude CLI that keeps its conversations, for resuming them over SSH. Not on the PATH: hosts without Claude are tested too.
COPY mock-claude.py /usr/local/share/beagle-fixtures/mock-claude.py
RUN chmod +x /usr/local/share/beagle-fixtures/mock-claude.py

# Store auth mode for runtime inspection
ENV SSH_AUTH_MODE=$AUTH_MODE

# Entrypoint: start sshd and optionally the workspace server daemon
COPY entrypoint.sh /entrypoint.sh
RUN chmod +x /entrypoint.sh

# Expose SSH port
EXPOSE 22

# Health check - SSH server responding
HEALTHCHECK --interval=5s --timeout=3s --start-period=10s --retries=3 \
    CMD bash -c 'echo > /dev/tcp/localhost/22' || exit 1

ENTRYPOINT ["/entrypoint.sh"]
