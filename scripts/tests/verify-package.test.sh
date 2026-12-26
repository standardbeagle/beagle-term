#!/usr/bin/env bash
# Tests for scripts/verify-package.ps1: it must read a package to the end and list what is wrong. A script error
# instead ("Cannot bind argument to parameter 'Path' ...") fails every package, good ones included, and no other
# check here runs it: it was found by a deploy that could not ship.
#
#   bash scripts/tests/verify-package.test.sh
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
command -v pwsh >/dev/null || { echo "skip: pwsh is not installed"; exit 0; }
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# A stand-in: PowerShell SDKs with and without the quiet logging config beside them.
mkdir -p "$work/pkg/session-server/linux-x64" "$work/pkg/session-server/linux-x64-fd"
for dir in . session-server/linux-x64 session-server/linux-x64-fd; do : > "$work/pkg/$dir/System.Management.Automation.dll"; done
echo '{"LogLevel":"Error"}' > "$work/pkg/powershell.config.json"
echo '{"LogLevel":"Verbose"}' > "$work/pkg/session-server/linux-x64-fd/powershell.config.json"

fails=0
expect() { if grep -qF -- "$2" <<<"$out"; then echo "ok   $1"; else echo "FAIL $1: no '$2'"; fails=$((fails + 1)); fi; }
refuse() { if grep -qF -- "$2" <<<"$out"; then echo "FAIL $1: '$2'"; fails=$((fails + 1)); else echo "ok   $1"; fi; }

for rid in linux-x64 win-x64; do
    if out="$(NO_COLOR=1 pwsh -NoProfile -File "$here/../verify-package.ps1" -Path "$work/pkg" -Rid "$rid" -SkipSmoke 2>&1)"; then
        echo "FAIL $rid: an incomplete package passed"; fails=$((fails + 1))
    fi
    refuse "$rid: the script itself does not fail" "Cannot bind argument"
    expect "$rid: it reaches its verdict" "Package verification FAILED for"
    refuse "$rid: a right config in the app directory is accepted" "in the app directory"
    expect "$rid: a missing config is named" "missing powershell.config.json beside the PowerShell SDK in session-server/linux-x64 "
    expect "$rid: a wrong log level is named" "powershell.config.json in session-server/linux-x64-fd does not set LogLevel Error"
done

# The Windows builders ask for the .NET runtime in the package, and in ptyhost/ as well.
check() { out="$(NO_COLOR=1 pwsh -NoProfile -File "$here/../verify-package.ps1" -Path "$work/pkg" -Rid win-x64 -SkipSmoke "$@" 2>&1)" || true; }
check
refuse "a package without the runtime is accepted when nobody asks for it" "carries no .NET runtime"
check -ExpectSelfContained
expect "a package without the runtime is refused when asked for" "carries no .NET runtime"
mkdir -p "$work/pkg/ptyhost"; : > "$work/pkg/coreclr.dll"
echo '{"runtimeOptions":{"framework":{}}}' > "$work/pkg/ptyhost/BeagleTerm.PtyHost.runtimeconfig.json"
check -ExpectSelfContained
refuse "the runtime in the package is seen" "carries no .NET runtime"
expect "a hole in the package's runtime is named" "missing hostfxr.dll "
refuse "ASP.NET Core is not asked for without beagle-web" "missing Microsoft.AspNetCore.dll"
: > "$work/pkg/beagle-web.runtimeconfig.json"
check -ExpectSelfContained
expect "beagle-web without ASP.NET Core is named" "missing Microsoft.AspNetCore.dll"
expect "a PTY host without a runtime is named" "missing ptyhost/coreclr.dll"
expect "a PTY host that asks for an installed .NET is named" "ptyhost/BeagleTerm.PtyHost.runtimeconfig.json asks for an installed .NET"
if [ "$fails" -ne 0 ]; then printf '%s\n' "$out"; echo "$fails failed"; exit 1; fi
echo "all passed"
