#!/usr/bin/env bash
# scripts/deploy-cache.sh: a deploy reuses a built output only when nothing that goes into it changed.
# What would ship a stale package, and is pinned here: a key that misses a change (edited, untracked,
# deleted file; a setting), an entry damaged since it was stored, and a project reference or linked file
# of the session server that the key's input list does not cover.
set -uo pipefail

REPO="$(cd "$(dirname "$0")/../.." && pwd)"
T="$(mktemp -d)"
trap 'rm -rf "$T"' EXIT
fails=0
ok() { echo "  ok   $1"; }
bad() { echo "  FAIL $1"; fails=$((fails + 1)); }
check() { if "${@:2}"; then ok "$1"; else bad "$1"; fi; }

# shellcheck source=../deploy-cache.sh
. "$REPO/scripts/deploy-cache.sh" || exit 1

# ---- keys, in a scratch repository -------------------------------------------------
git init -q "$T/repo"
mkdir -p "$T/repo/src/a" "$T/repo/other"
echo one > "$T/repo/src/a/f.cs"
echo x > "$T/repo/other/x"
git -C "$T/repo" add -A
git -C "$T/repo" -c user.name=t -c user.email=t@example.invalid commit -qm init
key() { (REPO_ROOT="$T/repo" deploy_cache_key "${1:-v1}" -- src/a); }
base="$(key)"
check "a key is a sha256" test "${#base}" = 64
check "the same inputs give the same key" test "$(key)" = "$base"
echo y > "$T/repo/other/x"
check "a file outside the inputs does not change it" test "$(key)" = "$base"
check "a setting changes it" test "$(key v2)" != "$base"
echo two > "$T/repo/src/a/f.cs"
check "an edited input changes it" test "$(key)" != "$base"
echo one > "$T/repo/src/a/f.cs"
echo new > "$T/repo/src/a/new.cs"
check "an untracked input changes it" test "$(key)" != "$base"
rm "$T/repo/src/a/new.cs" "$T/repo/src/a/f.cs"
check "a deleted input changes it" test "$(key)" != "$base"

# ---- entries -------------------------------------------------------------------------
export BEAGLE_BUILD_CACHE="$T/cache"
mkdir -p "$T/out/sub"
echo dll > "$T/out/a.dll"
echo so > "$T/out/sub/b.so"
chmod +x "$T/out/sub/b.so"
check "a miss before anything is stored" bash -c '. "$1"; ! deploy_cache_restore k abc "$2"' _ "$REPO/scripts/deploy-cache.sh" "$T/r0"
deploy_cache_store k abc "$T/out"
mkdir -p "$T/r1" && echo stale > "$T/r1/stale.dll"
check "a hit restores the files" deploy_cache_restore k abc "$T/r1"
check "with their content and modes" test "$(cat "$T/r1/a.dll")" = dll -a -x "$T/r1/sub/b.so"
check "and nothing that was in the destination before" test ! -e "$T/r1/stale.dll"
echo tampered > "$T/cache/k/abc/files/a.dll"
check "a damaged entry is a miss" bash -c '. "$1"; ! deploy_cache_restore k abc "$2"' _ "$REPO/scripts/deploy-cache.sh" "$T/r2"
check "and is removed" test ! -e "$T/cache/k/abc"
deploy_cache_store k abc "$T/out"
echo more > "$T/cache/k/abc/files/extra.dll"
check "an entry with a file it was not stored with is a miss" bash -c '. "$1"; ! deploy_cache_restore k abc "$2"' _ "$REPO/scripts/deploy-cache.sh" "$T/r3"
for i in 1 2 3 4 5 6 7; do deploy_cache_store k "key$i" "$T/out"; sleep 0.05; done
check "only the newest entries are kept" test "$(ls "$T/cache/k" | wc -l)" -le 3
check "including the last one stored" test -d "$T/cache/k/key7"
check "with no cache configured there is never a hit" bash -c '. "$1"; unset BEAGLE_BUILD_CACHE; ! deploy_cache_restore k key7 "$2"' _ "$REPO/scripts/deploy-cache.sh" "$T/r4"

# ---- file times made from content, so the push can compare by size and time -----------
mkdir -p "$T/m1" "$T/m2"
echo same > "$T/m1/f"; echo same > "$T/m2/f"; echo aaaa > "$T/m1/g"; echo bbbb > "$T/m2/g"
touch -d @1000 "$T/m1/f"; touch -d @2000 "$T/m2/f"
deploy_stamp_content_times "$T/m1"; deploy_stamp_content_times "$T/m2"
mtime() { stat -c %Y "$1"; }
check "the same content gets the same time" test "$(mtime "$T/m1/f")" = "$(mtime "$T/m2/f")"
check "different content of one size gets another" test "$(mtime "$T/m1/g")" != "$(mtime "$T/m2/g")"

# ---- the session server payload's inputs cover what its projects read ------------------
covered() { # <repo-relative path>
    local input
    for input in "${DEPLOY_PAYLOAD_INPUTS[@]}"; do
        case "$1/" in "$input"/*) return 0 ;; esac
    done
    return 1
}
queue=(src/BeagleTerm.SessionServer/BeagleTerm.SessionServer.csproj)
seen=" "
checked=0
while [ "${#queue[@]}" -gt 0 ]; do
    proj="${queue[0]}"; queue=("${queue[@]:1}")
    case "$seen" in *" $proj "*) continue ;; esac
    seen="$seen$proj "
    covered "$proj" || bad "payload inputs miss the project $proj"
    # Relative references out of the project: ProjectReference, linked Compile, EmbeddedResource, Import. The
    # dev-only tmux shim's Go sources are a list of globs, covered by tools/bctl.
    while IFS= read -r ref; do
        ref="${ref//\\//}"
        path="$(cd "$REPO/$(dirname "$proj")" && realpath -m --relative-to="$REPO" "$ref")"
        checked=$((checked + 1))
        covered "$path" || bad "payload inputs miss $path (referenced by $proj)"
        case "$path" in *.csproj) queue+=("$path") ;; esac
    done < <(grep -oE '(Include|Project)="\.\.\\[^";*]+"' "$REPO/$proj" | sed -E 's/^[A-Za-z]+="//; s/"$//')
done
check "the project files were actually read ($checked references)" test "$checked" -ge 6

[ "$fails" = 0 ] && echo "deploy-cache: all passed" || { echo "deploy-cache: $fails FAILED"; exit 1; }
