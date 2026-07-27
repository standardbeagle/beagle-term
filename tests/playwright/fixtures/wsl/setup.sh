#!/bin/bash
# setup.sh - Verify pwsh available in WSL, create test alias if needed
# This script runs inside WSL to verify PowerShell Core is available
# Usage: wsl bash fixtures/wsl/setup.sh

set -e

# Check for PowerShell Core (pwsh)
if command -v pwsh >/dev/null 2>&1; then
    PWSH_PATH=$(command -v pwsh)
    echo "OK: PowerShell Core found at $PWSH_PATH"
    pwsh --version
    exit 0
fi

# pwsh not found - provide installation instructions
echo "WARNING: PowerShell Core (pwsh) not found in WSL"
echo ""
echo "To install PowerShell Core in WSL, run:"
echo "  sudo apt-get update"
echo "  sudo apt-get install -y wget apt-transport-https software-properties-common"
echo "  wget -q \"https://packages.microsoft.com/config/ubuntu/\$(lsb_release -rs)/packages-microsoft-prod.deb\""
echo "  sudo dpkg -i packages-microsoft-prod.deb"
echo "  sudo apt-get update"
echo "  sudo apt-get install -y powershell"
echo ""
echo "Or use the snap package:"
echo "  sudo snap install powershell --classic"
echo ""
echo "After installation, verify with: wsl which pwsh"

exit 1
