#!/bin/bash
# check.sh - Verify WSL is available and configured
# This script runs from Windows to check WSL availability
# Usage: wsl bash fixtures/wsl/check.sh

set -e

# Verify we're running inside WSL
if [[ ! -f /proc/version ]]; then
    echo "ERROR: /proc/version not found - not running in WSL"
    exit 1
fi

if ! grep -qi microsoft /proc/version; then
    echo "ERROR: /proc/version does not indicate WSL environment"
    exit 1
fi

echo "OK: Running in WSL environment"

# Check for common WSL indicators
if [[ -d /mnt/c ]]; then
    echo "OK: Windows drive mounted at /mnt/c"
fi

# Check if we have basic utilities
command -v bash >/dev/null 2>&1 || { echo "ERROR: bash not found"; exit 1; }
echo "OK: bash available at $(command -v bash)"

exit 0
