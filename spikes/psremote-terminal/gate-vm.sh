#!/bin/bash
# On the VM host: one throwaway Windows VM, the gate in it, and the VM is gone again.
set -euo pipefail
export PATH="$HOME/.local/bin:$PATH" FLEET_VM_HOST=local
here=$(dirname "$(readlink -f "$0")"); vm=psremote-gate
pwsh -NoProfile -File "$here/check.ps1"
trap 'fleet-vm down $vm || true' EXIT
fleet-vm up win2025 --name $vm --ttl 80m
fleet-vm exec $vm -- 'New-Item -ItemType Directory -Force C:\s | Out-Null'
fleet-vm cp "$here"/*.cs "$here"/*.ps1 $vm:C:/s/
fleet-vm exec $vm -- 'pwsh -NoProfile -ExecutionPolicy Bypass -File C:\s\setup.ps1; exit $LASTEXITCODE'
log=$(mktemp); timeout 40m fleet-vm exec $vm -- 'pwsh -NoProfile -ExecutionPolicy Bypass -File C:\s\gate.ps1; exit $LASTEXITCODE' | tee "$log"
grep -c RESULT "$log"; grep -q 'gate: END' "$log"
