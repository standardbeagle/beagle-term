#!/usr/bin/env bash
# Precompiling the app's own session server (Precompile.targets) must not reach what is uploaded to WSL/SSH hosts:
#   - no payload carries a file it precompiles, and verify-package.ps1 says so when one does;
#   - a payload's version hash is the same when it is built again in the same folders with a precompiled server built
#     in between. Another hash makes every host ask for, and upload, a server that did not change;
#   - the session server that the app's publish builds from inside itself stays in the folder without a RID, where
#     scripts/publish-windows.ps1 looks for the tool that computes those hashes.
#   - BEAGLE_PRECOMPILE_PAYLOAD=on (scripts/build.sh) builds whole, precompiled payloads for a trial, which a package
#     refuses, and leaves nothing behind that changes the next ordinary payload.
# Publishes the session server twelve times (some minutes).
#
#   bash scripts/tests/precompiled.test.sh
set -euo pipefail

repo="$(cd "$(dirname "$0")/../.." && pwd)"
project="$repo/src/BeagleTerm.SessionServer/BeagleTerm.SessionServer.csproj"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
pkg="$work/pkg"
payloads="$pkg/session-server"
BEAGLE_COMMIT_DATE="$(git -C "$repo" log -1 --format=%cI)"
export BEAGLE_COMMIT_DATE

publish() { dotnet publish "$project" -c Release -r linux-x64 --no-restore --nologo -v:q "$@"; }
# As scripts/build.sh publishes them: the framework-dependent one in an output tree of its own.
publish_payloads() {
    publish -p:SelfContained=true -o "$payloads/linux-x64"
    publish -p:SelfContained=false -p:OutputPath=bin/Release/net10.0/linux-x64-fd/ \
        -p:IntermediateOutputPath=obj/Release/net10.0/linux-x64-fd/ -o "$payloads/linux-x64-fd"
}
hashes() { for v in linux-x64 linux-x64-fd; do echo "$v $(dotnet "$payloads/linux-x64-fd/BeagleTerm.SessionServer.dll" --hash-dir "$payloads/$v")"; done; }
verify() { pwsh -NoProfile -File "$repo/scripts/verify-package.ps1" -Path "$pkg" -Rid linux-x64 -PrecompiledOnly -ExpectPrecompiled 2>&1; }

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

publish_payloads
first="$(hashes)"
# Both kinds: the self-contained one shares its folders with the self-contained payload.
publish -p:BeaglePrecompile=true -p:SelfContained=true -o "$work/server-sc"
publish -p:BeaglePrecompile=true -o "$work/server"
find "$work/server" -maxdepth 1 -type f -exec cp -f {} "$pkg/" \;

# The same folders again, from scratch, the precompiled build's leftovers included in what must not matter.
rm -rf "$payloads"
publish_payloads
second="$(hashes)"
if [ "$first" = "$second" ]; then ok "a payload keeps its hash beside a precompiled server"; else bad "a payload's hash changed: $first -> $second"; fi
rm -rf "$payloads" "$repo/src/BeagleTerm.SessionServer/obj/Release/net10.0/linux-x64" "$repo/src/BeagleTerm.SessionServer/bin/Release/net10.0/linux-x64" \
    "$repo/src/BeagleTerm.SessionServer/obj/Release/net10.0/linux-x64-fd" "$repo/src/BeagleTerm.SessionServer/bin/Release/net10.0/linux-x64-fd"
publish_payloads
third="$(hashes)"
if [ "$first" = "$third" ]; then ok "and when it is compiled again"; else bad "a rebuilt payload's hash changed: $first -> $third"; fi

if out="$(verify)"; then ok "the server is precompiled and the payloads are not"; else bad "verify-package refuses a right package: $out"; fi
cp -f "$payloads/linux-x64-fd/BeagleTerm.Core.dll" "$work/core.dll"
cp -f "$pkg/BeagleTerm.Core.dll" "$payloads/linux-x64-fd/BeagleTerm.Core.dll"
if out="$(verify)"; then bad "a precompiled file in a payload passed"; elif grep -q 'session-server/linux-x64-fd carries precompiled files (BeagleTerm.Core.dll)' <<<"$out"; then ok "a precompiled file in a payload is refused"; else bad "refused for another reason: $out"; fi
cp -f "$work/core.dll" "$payloads/linux-x64-fd/BeagleTerm.Core.dll"
cp -f "$work/core.dll" "$pkg/BeagleTerm.Core.dll"
if out="$(verify)"; then bad "a server that is not precompiled passed"; elif grep -q 'BeagleTerm.Core.dll is not precompiled' <<<"$out"; then ok "a server that is not precompiled is refused"; else bad "refused for another reason: $out"; fi

# The trial payloads, as scripts/build.sh makes them, and an ordinary one after them. build.sh restores with the
# precompiling property, as it does for a release, so this is also the order of a trial followed by a release.
trial="$repo/publish/session-server-precompiled"
trap 'rm -rf "$work" "$repo/publish/session-server-precompiled"' EXIT
if BEAGLE_PRECOMPILE_PAYLOAD=on BEAGLE_RIDS=linux-x64 bash "$repo/scripts/build.sh" >"$work/refused.log" 2>&1; then bad "a build that names an app ran as a trial"; elif grep -q 'builds no app' "$work/refused.log"; then ok "a build that names an app is refused as a trial"; else bad "refused for another reason: $(cat "$work/refused.log")"; fi
# From scratch, so that the trial makes every file itself instead of taking an ordinary build's.
rm -rf "$repo/src/BeagleTerm.SessionServer/obj/Release/net10.0/linux-x64" "$repo/src/BeagleTerm.SessionServer/bin/Release/net10.0/linux-x64" \
    "$repo/src/BeagleTerm.SessionServer/obj/Release/net10.0/linux-x64-fd" "$repo/src/BeagleTerm.SessionServer/bin/Release/net10.0/linux-x64-fd"
if BEAGLE_PRECOMPILE_PAYLOAD=on BEAGLE_SERVER_RIDS=linux-x64 bash "$repo/scripts/build.sh" >"$work/trial.log" 2>&1; then ok "build.sh builds the trial payloads"; else bad "build.sh failed on the trial payloads"; tail -40 "$work/trial.log"; fi
cp -f "$work/server/BeagleTerm.Core.dll" "$pkg/BeagleTerm.Core.dll"
rm -rf "$payloads"
mkdir -p "$payloads"
cp -a "$trial/linux-x64" "$trial/linux-x64-fd" "$payloads/"
out="$(verify)" || true
for v in linux-x64 linux-x64-fd; do
    if grep "session-server/$v carries precompiled files" <<<"$out" | grep 'BeagleTerm.SessionServer.dll' | grep -q 'System.Management.Automation.dll'; then ok "the trial's $v is precompiled, and a package refuses it"; else bad "the trial's $v: $out"; fi
    missing=""
    for f in bctl beaglectl program-ask tmux-shim/tmux agent-plugin NOTICE; do [ -e "$trial/$v/$f" ] || missing="$missing $f"; done
    if [ -z "$missing" ] && [ -s "$trial/$v.tar.gz" ]; then ok "the trial's $v is whole ($(du -m "$trial/$v.tar.gz" | cut -f1) MB to upload)"; else bad "the trial's $v lacks:$missing (or its archive)"; fi
    if [ "$(cat "$trial/$v.hash")" = "$(hashes | sed -n "s/^$v //p")" ]; then ok "the trial's $v carries its own hash"; else bad "the trial's $v.hash does not match its files"; fi
done
if [ "$("$trial/linux-x64/BeagleTerm.SessionServer" --hash-dir "$trial/linux-x64")" = "$(cat "$trial/linux-x64.hash")" ]; then ok "the trial's self-contained server starts"; else bad "the trial's self-contained server does not start"; fi
rm -rf "$payloads"
publish_payloads
fourth="$(hashes)"
if [ "$first" = "$fourth" ]; then ok "the next ordinary payload is what it was before the trial"; else bad "the trial changed the next ordinary payload: $first -> $fourth"; fi

if [ "$fails" -ne 0 ]; then echo "$fails failed"; exit 1; fi
echo "all passed"
