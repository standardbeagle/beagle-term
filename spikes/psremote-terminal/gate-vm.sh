#!/bin/bash
# On the VM host: one throwaway Windows VM, the gate (or the script named, e.g. steps) in it, and the VM is gone again.
set -euo pipefail
export PATH="$HOME/.local/bin:$PATH" FLEET_VM_HOST=local
here=$(dirname "$(readlink -f "$0")"); vm=psremote-gate; what=${1:-gate}
pwsh -NoProfile -File "$here/check.ps1"
trap 'fleet-vm down $vm || true' EXIT
fleet-vm up win2025 --name $vm --ttl 80m
# --logon: an ssh key logon holds no password, and WinRM refuses even an explicit credential in it (0x8009030d).
fleet-vm exec $vm -- 'New-Item -ItemType Directory -Force C:\s | Out-Null'
fleet-vm cp "$here"/*.cs "$here"/*.ps1 $vm:C:/s/
fleet-vm exec $vm --logon -- 'pwsh -NoProfile -ExecutionPolicy Bypass -File C:\s\setup.ps1; exit $LASTEXITCODE'
log=$(mktemp); timeout 40m fleet-vm exec $vm --logon -- 'pwsh -NoProfile -ExecutionPolicy Bypass -File C:\s\'"$what"'.ps1; exit $LASTEXITCODE' | tee "$log"
grep -c RESULT "$log"; grep -q "$what: END" "$log"
