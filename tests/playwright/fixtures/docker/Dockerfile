# Docker test fixture container for BeagleTerm PTY session tests
FROM ubuntu:22.04

ENV DEBIAN_FRONTEND=noninteractive

# Install bash, common utilities, and PowerShell Core
RUN apt-get update && apt-get install -y \
    wget \
    curl \
    sudo \
    htop \
    procps \
    && rm -rf /var/lib/apt/lists/*

# Install PowerShell Core
RUN wget -q https://packages.microsoft.com/config/ubuntu/22.04/packages-microsoft-prod.deb -O /tmp/packages-microsoft-prod.deb \
    && dpkg -i /tmp/packages-microsoft-prod.deb \
    && apt-get update \
    && apt-get install -y powershell \
    && rm -rf /var/lib/apt/lists/* /tmp/packages-microsoft-prod.deb

# Create test user
RUN useradd -m -s /bin/bash testuser \
    && echo 'testuser:testpass' | chpasswd \
    && echo 'testuser ALL=(ALL) NOPASSWD:ALL' >> /etc/sudoers

USER testuser
WORKDIR /home/testuser

# Keep container running for docker exec / BeagleTerm PTY attach
CMD ["tail", "-f", "/dev/null"]
