#!/usr/bin/env bash
# Precompiling the session server (Precompile.targets), beside the app and in what is uploaded to WSL/SSH hosts:
#   - both are machine code, and verify-package.ps1 says so when one is not;
#   - a payload's version hash is the same when it is built again, in the same folders and from scratch. Another hash
#     makes every host ask for, and upload, a server that did not change;
#   - BEAGLE_PRECOMPILE_PAYLOAD=off, the way back, gives payloads without machine code and leaves nothing behind that
#     changes the next precompiled one;
#   - the session server that the app's publish builds from inside itself stays in the folder without a RID, where
#     scripts/publish-windows.ps1 looks for the tool that computes those hashes.
# Publishes the session server twelve times (some minutes).
#
#   bash scripts/tests/precompiled.test.sh
set -euo pipefail

repo="$(cd "$(dirname "$0")/../.." && pwd)"
project="$repo/src/BeagleTerm.SessionServer/BeagleTerm.SessionServer.csproj"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
pkg="$work/pkg"
payloads="$work/session-server"
mkdir -p "$pkg"
BEAGLE_COMMIT_DATE="$(git -C "$repo" log -1 --format=%cI)"
export BEAGLE_COMMIT_DATE

publish() { dotnet publish "$project" -c Release -r linux-x64 --no-restore --nologo -v:q "$@"; }
# As scripts/build.sh publishes them: the framework-dependent one in an output tree of its own.
publish_payloads() { # <true|false>: precompiled
    rm -rf "$payloads"
    publish "-p:BeaglePrecompile=$1" -p:SelfContained=true -o "$payloads/linux-x64"
    publish "-p:BeaglePrecompile=$1" -p:SelfContained=false -p:OutputPath=bin/Release/net10.0/linux-x64-fd/ \
        -p:IntermediateOutputPath=obj/Release/net10.0/linux-x64-fd/ -o "$payloads/linux-x64-fd"
}
from_scratch() {
    rm -rf "$repo/src/BeagleTerm.SessionServer/obj/Release/net10.0/linux-x64" "$repo/src/BeagleTerm.SessionServer/bin/Release/net10.0/linux-x64" \
        "$repo/src/BeagleTerm.SessionServer/obj/Release/net10.0/linux-x64-fd" "$repo/src/BeagleTerm.SessionServer/bin/Release/net10.0/linux-x64-fd"
}
hashes() { for v in linux-x64 linux-x64-fd; do echo "$v $(dotnet "$payloads/linux-x64-fd/BeagleTerm.SessionServer.dll" --hash-dir "$payloads/$v")"; done; }
# As the package carries them: packed, each with its list, and no folder.
pack() {
    mkdir -p "$pkg/session-server"
    for v in linux-x64 linux-x64-fd; do
        tar -C "$payloads/$v" -czf "$pkg/session-server/$v.tar.gz" .
        dotnet "$payloads/linux-x64-fd/BeagleTerm.SessionServer.dll" --list-dir "$payloads/$v" >"$pkg/session-server/$v.list"
    done
}
verify() { pack; pwsh -NoProfile -File "$repo/scripts/verify-package.ps1" -Path "$pkg" -Rid linux-x64 -PrecompiledOnly -ExpectPrecompiled -PayloadPrecompiled "$1" 2>&1; }
refused() { # <on|off> <pattern> <what>
    local out
    if out="$(verify "$1")"; then bad "$3 passed"; elif grep -q "$2" <<<"$out"; then ok "$3 is refused"; else bad "$3 was refused for another reason: $out"; fi
}

fails=0
ok() { echo "ok   $1"; }
bad() { echo "FAIL $1"; fails=$((fails + 1)); }

dotnet restore "$project" -p:BeaglePrecompile=true --nologo -v:q

# As the app's publish runs it, on a tree that has not built the server without a RID.
nested="$repo/src/BeagleTerm.SessionServer/bin/Release/net10.0/BeagleTerm.SessionServer.dll"
rm -f "$nested"
dotnet msbuild "$repo/src/BeagleTerm/BeagleTerm.csproj" -t:BuildLocalSessionServer -nologo -v:q \
    -p:Configuration=Release -p:RuntimeIdentifier=linux-x64 -p:_IsPublishing=true -p:BeaglePrecompile=true
if [ -f "$nested" ]; then ok "the server built inside the app's publish is where the hash tool is looked for"; else bad "the server built inside the app's publish is not at $nested"; fi

publish_payloads true
first="$(hashes)"
# Two empty answers would be equal too.
if [ "$(grep -cE '^linux-x64(-fd)? [0-9a-f]{64}$' <<<"$first")" = 2 ]; then ok "both payloads have a hash"; else bad "no hash for both payloads: $first"; fi
# A last result that is newer than its input must not be taken for this build's: here another library under Core's name.
r2r="$repo/src/BeagleTerm.SessionServer/obj/Release/net10.0/linux-x64-fd/R2R"
if [ -f "$r2r/BeagleTerm.Core.dll" ]; then ok "the last results are where the next step puts a stale one"; else bad "no $r2r/BeagleTerm.Core.dll"; fi
cp -f "$r2r/BeagleTerm.Services.dll" "$r2r/BeagleTerm.Core.dll"
touch -d '1 hour' "$r2r/BeagleTerm.Core.dll"
if [ "$("$payloads/linux-x64/BeagleTerm.SessionServer" --hash-dir "$payloads/linux-x64")" = "$(sed -n 's/^linux-x64 //p' <<<"$first")" ]; then ok "the self-contained payload starts"; else bad "the self-contained payload does not start"; fi
# Both kinds: the self-contained one shares its folders with the self-contained payload.
publish -p:BeaglePrecompile=true -p:SelfContained=true -o "$work/server-sc"
publish -p:BeaglePrecompile=true -o "$work/server"

publish_payloads true
second="$(hashes)"
if [ "$first" = "$second" ]; then ok "a payload keeps its hash when it is built again"; else bad "a payload's hash changed: $first -> $second"; fi
from_scratch
publish_payloads true
third="$(hashes)"
if [ "$first" = "$third" ]; then ok "and when it is compiled again"; else bad "a rebuilt payload's hash changed: $first -> $third"; fi

find "$work/server" -maxdepth 1 -type f -exec cp -f {} "$pkg/" \;
# The list says the same as the archive (verify-package compares them in a whole run).
pack
for v in linux-x64 linux-x64-fd; do
    if diff <(tar -tvzf "$pkg/session-server/$v.tar.gz" | awk '$1 !~ /^d/ && $6 !~ /\.pdb$/ {sub(/^\.\//, "", $6); print $3 "\t" $6}' | LC_ALL=C sort) \
        <(LC_ALL=C sort "$pkg/session-server/$v.list") >"$work/diff" && [ -s "$pkg/session-server/$v.list" ]; then ok "the list of $v is what its archive holds"
    else bad "the list of $v differs from its archive: $(head -5 "$work/diff")"; fi
done
if out="$(verify on)"; then ok "the server and the payloads are precompiled"; else bad "verify-package refuses a right package: $out"; fi
refused off 'session-server/linux-x64-fd carries precompiled files' "a precompiled payload in a package built without them"
cp -f "$payloads/linux-x64-fd/BeagleTerm.Core.dll" "$work/core.dll"

# The way back. Straight after the precompiled ones, in the same folders.
publish_payloads false
if out="$(verify off)"; then ok "BEAGLE_PRECOMPILE_PAYLOAD=off: no payload carries machine code"; else bad "the payloads built without it: $out"; fi
refused on 'session-server/linux-x64-fd: BeagleTerm.SessionServer.dll, BeagleTerm.Core.dll, System.Management.Automation.dll missing or not precompiled' "a payload that is not precompiled"
plain="$payloads/linux-x64-fd/BeagleTerm.Core.dll"
cp -f "$plain" "$work/plain.dll"
cp -f "$work/core.dll" "$plain"
refused off 'session-server/linux-x64-fd carries precompiled files (BeagleTerm.Core.dll)' "one precompiled file in a plain payload"
cp -f "$work/plain.dll" "$plain"
cp -f "$work/plain.dll" "$pkg/BeagleTerm.Core.dll"
refused off 'BeagleTerm.Core.dll is not precompiled' "a server that is not precompiled"

publish_payloads true
fourth="$(hashes)"
if [ "$first" = "$fourth" ]; then ok "the next precompiled payload is what it was before"; else bad "a build without machine code changed the next payload: $first -> $fourth"; fi

rc=0
BEAGLE_PRECOMPILE_PAYLOAD=yes bash "$repo/scripts/build.sh" >"$work/refused.log" 2>&1 || rc=$?
if [ "$rc" = 2 ] && grep -q "is 'on' or 'off'" "$work/refused.log"; then ok "build.sh refuses another value of the switch"; else bad "build.sh with another value of the switch: exit $rc"; fi

if [ "$fails" -ne 0 ]; then echo "$fails failed"; exit 1; fi
echo "all passed"
