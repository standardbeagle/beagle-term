#!/usr/bin/env bash
# Generates test SSH keys for different auth types.
# Run once during initial setup. Keys are checked into the repo
# (they're test-only keys for Docker fixtures, not real credentials).

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR"

# RSA key (existing test_key — keep as-is if it exists)
if [ ! -f test_key ]; then
    echo "Generating RSA test key..."
    ssh-keygen -t rsa -b 4096 -f test_key -N "" -C "beagle-test-rsa"
fi

# ED25519 key
if [ ! -f test_key_ed25519 ]; then
    echo "Generating ED25519 test key..."
    ssh-keygen -t ed25519 -f test_key_ed25519 -N "" -C "beagle-test-ed25519"
fi

# ECDSA key
if [ ! -f test_key_ecdsa ]; then
    echo "Generating ECDSA test key..."
    ssh-keygen -t ecdsa -b 384 -f test_key_ecdsa -N "" -C "beagle-test-ecdsa"
fi

# Password-protected key (passphrase: "testphrase")
if [ ! -f test_key_passphrase ]; then
    echo "Generating passphrase-protected RSA key..."
    ssh-keygen -t rsa -b 4096 -f test_key_passphrase -N "testphrase" -C "beagle-test-passphrase"
fi

echo "==> All test keys generated."
echo "    test_key           — RSA (no passphrase)"
echo "    test_key_ed25519   — ED25519 (no passphrase)"
echo "    test_key_ecdsa     — ECDSA (no passphrase)"
echo "    test_key_passphrase — RSA (passphrase: testphrase)"
