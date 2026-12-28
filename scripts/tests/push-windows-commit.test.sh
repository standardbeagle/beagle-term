#!/usr/bin/env bash
# Tests for scripts/push-windows-commit.sh through push-windows.sh itself, with no network and no Windows machine: a
# fake `ssh` on PATH runs the remote side in a local bash on a directory that stands for %USERPROFILE%, a fake `rsync`
# puts the package's commit file into .incoming, and the fake install puts it into the install directory. Git is real.
#
#   bash scripts/tests/push-windows-commit.test.sh
#
# What it proves: a push that would go back, or that carries a commit which is not on main, sends nothing unless
# --allow-older is given; a commit the checkout does not know is looked for once; an install without a commit is let
# through once; and of two pushes at once, the one with the older build does not win by being slower.
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
work="$(mktemp -d)"
pids=()
cleanup() {
    local p
    for p in ${pids[@]+"${pids[@]}"}; do kill "$p" 2>/dev/null || true; done
    rm -rf "$work"
}
trap cleanup EXIT

out="$work/out"
fail() { echo "FAIL: $*" >&2; sed 's/^/  output: /' "$out" >&2 2>/dev/null || true; exit 1; }
ok() { echo "ok - $* (${SECONDS}s)"; }

export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_SYSTEM=/dev/null
export GIT_AUTHOR_NAME=t GIT_AUTHOR_EMAIL=t@example.invalid GIT_COMMITTER_NAME=t GIT_COMMITTER_EMAIL=t@example.invalid

# main: old - mid - new; a branch from mid. `upstream` is what the push asks for main; `repo` has no remote, as a
# fleet runner's checkout has none, and starts out knowing no more than `mid`.
upstream="$work/upstream"
git init -q -b main "$upstream"
commit() { git -C "$upstream" commit -q --allow-empty -m "$1"; git -C "$upstream" rev-parse HEAD; }
old=$(commit old); mid=$(commit mid)
repo="$work/repo"
git clone -q "$upstream" "$repo"
git -C "$repo" remote remove origin
new=$(commit new)
git -C "$upstream" checkout -q -b topic "$mid"
branch=$(commit branch)
git -C "$upstream" checkout -q main
stranger=1111111111111111111111111111111111111111

mkdir -p "$repo/scripts" "$repo/publish/win-x64" "$work/bin" "$work/home"
cp "$here/../push-windows.sh" "$here/../push-windows-lock.sh" "$here/../push-windows-commit.sh" \
    "$here/../deploy-steps.sh" "$here/../deploy-cache.sh" "$repo/scripts/"
: > "$repo/publish/win-x64/BeagleTerm.exe"

export LOG="$work/log" MARKS="$work/marks" FAKE_HOME="$work/home" FAKE_PROFILE="$work/profile"
app="$FAKE_PROFILE/.local/opt/beagle-term"
cat > "$work/bin/ssh" <<'FAKE'
#!/usr/bin/env bash
while [ $# -gt 0 ]; do case "$1" in -o) shift 2 ;; -*) shift ;; *) break ;; esac; done
shift   # the host
cmd="${*//\/mnt\/fake-profile/$FAKE_PROFILE}"
case "$cmd" in
    *USERPROFILE*) echo /mnt/fake-profile ;;
    *push-windows-apply.ps1*)
        echo install >> "$LOG"
        case "$cmd" in *"-ExpectInstalled $(cut -d" " -f1 "$FAKE_PROFILE/.local/opt/beagle-term/build-commit" 2>/dev/null || echo "${FAKE_EXPECT:-none}")"*) ;;
            *) echo "the install was told something else: ${cmd##*-ExpectInstalled }"; exit 1 ;; esac
        mark=$(cat "$FAKE_PROFILE/.local/opt/beagle-term.incoming/push-mark")
        [[ "$mark" =~ ^[0-9a-f]{32}$ ]] || { echo "not a push mark: $mark"; exit 1; }
        case "$cmd" in *"-ExpectSource $mark "*) ;; *) echo "the install was told of another push than $mark"; exit 1 ;; esac
        echo "$mark" >> "$MARKS"
        mkdir -p "$FAKE_PROFILE/.local/opt/beagle-term"
        cp "$FAKE_PROFILE/.local/opt/beagle-term.incoming/build-commit" "$FAKE_PROFILE/.local/opt/beagle-term/build-commit" ;;
    *INSTALLED*) [ -z "${FAKE_READ_FAILS:-}" ] || exit 255; exec bash -c "$cmd" ;;
    *) HOME="$FAKE_HOME" BEAGLE_PUSH_LOCK_DIR="$FAKE_HOME/lock" exec bash -c "$cmd" ;;
esac
FAKE
cat > "$work/bin/rsync" <<'FAKE'
#!/usr/bin/env bash
echo rsync >> "$LOG"
sleep "${FAKE_RSYNC_SECS:-0}"
# The commit file and the push's mark are away while the folder changes and are not part of that sync; the mark comes last.
incoming="$FAKE_PROFILE/.local/opt/beagle-term.incoming"
for a in "$@"; do
    case "$a" in
        */publish/win-x64/)
            [ ! -e "$incoming/build-commit" ] || { echo "the folder is changed while it names a commit"; exit 1; }
            [ ! -e "$incoming/push-mark" ] || { echo "the folder is changed while it has a push's mark"; exit 1; }
            case " $* " in *" --exclude /build-commit "*) ;; *) echo "the commit file is not sent last"; exit 1 ;; esac
            case " $* " in *" --exclude /push-mark "*) ;; *) echo "a mark in the package would be sent"; exit 1 ;; esac ;;
        */publish/win-x64/build-commit)
            [ ! -e "$incoming/push-mark" ] || { echo "the mark is written before the commit file"; exit 1; }
            cp "$a" "$incoming/" ;;
    esac
done
FAKE
chmod +x "$work/bin/ssh" "$work/bin/rsync"
export PATH="$work/bin:$PATH" BEAGLE_PUSH_MAIN_URL="$upstream"

# push <package line> [option...]: the package says <line>.
push() {
    local line="$1"; shift
    printf '%s\n' "$line" > "$repo/publish/win-x64/build-commit"
    : > "$LOG"
    bash "$repo/scripts/push-windows.sh" --no-build "$@" fakehost > "$out" 2>&1
}
installed() { mkdir -p "$app"; printf '%s\n' "$1" > "$app/build-commit"; }
now_installed() { [ "$(cat "$app/build-commit")" = "$1" ] || fail "$2: installed is $(cat "$app/build-commit")"; }
# refused <what> <pattern> <package line>: the push fails, says why, and sent nothing.
refused() {
    if push "$3"; then fail "$1: went through"; fi
    grep -q -- "$2" "$out" || fail "$1: does not say '$2'"
    [ ! -s "$LOG" ] || fail "$1: something was sent"
}
mkdir -p "$FAKE_PROFILE"

# --- going forward ---------------------------------------------------------------------------------------
push "$old" || fail "a first install was refused"
now_installed "$old" "a first install"
push "$mid" || fail "a newer build was refused"
now_installed "$mid" "a newer build"
push "$mid" || fail "the same build was refused"
ok "a first install, a newer build and the same build again go through"
[ "$(wc -l < "$MARKS")" = 3 ] || fail "not every install was told its push's mark"
[ -z "$(sort "$MARKS" | uniq -d)" ] || fail "two pushes have the same mark"
ok "each push has a mark of its own, two of the same commit included"

# --- going back ------------------------------------------------------------------------------------------
refused "an older build" "is newer than this package" "$old"
now_installed "$mid" "a refused push"
push "$old" --allow-older || fail "--allow-older was refused"
now_installed "$old" "--allow-older"
ok "an older build is refused, and goes through with --allow-older"

# --- a commit the checkout does not know: main is asked, once ---------------------------------------------
installed "$new"
refused "an installed build this checkout does not know yet" "is newer than this package" "$mid"
installed "$stranger"
refused "an installed build nobody knows" "neither this checkout nor main knows" "$mid"
git -C "$repo" cat-file -e "$new^{commit}" || fail "main was not fetched"
if BEAGLE_PUSH_MAIN_URL="$work/nowhere" push "$branch"; then fail "a package nobody could place went through"; fi
grep -q 'could not fetch main' "$out" || fail "main was not asked for the package's commit"
# Two commits it cannot place: still one question.
BEAGLE_PUSH_MAIN_URL="$work/nowhere" push "$branch" --allow-older || fail "--allow-older over an unknown commit was refused"
[ "$(grep -c 'could not fetch main' "$out")" = 1 ] || fail "main was not asked exactly once"
ok "a commit the checkout does not know is looked for in main once; still unknown is refused"

# --- a shallow checkout: the installed commit lies before its boundary ---------------------------------------
cp -r "$repo" "$work/repo-full"
rm -rf "$repo/.git"
git clone -q --bare --depth 1 "file://$upstream" "$repo/.git"
git -C "$repo" config core.bare false
git -C "$repo" remote remove origin
[ "$(git -C "$repo" rev-parse --is-shallow-repository)" = true ] || fail "the checkout is not shallow"
installed "$old"
push "$new" || fail "a newer build from a shallow checkout was refused"
now_installed "$new" "a push from a shallow checkout"
rm -rf "$repo"
mv "$work/repo-full" "$repo"
ok "a shallow checkout gets the history it needs to compare"

# --- branches and uncommitted changes ---------------------------------------------------------------------
installed "$old"
git -C "$repo" fetch -q "$upstream" topic
refused "a branch's build" "is not known to be on main" "$branch"
push "$branch" --allow-older || fail "--allow-older for a branch was refused"
refused "main over a branch's build it does not contain" "does not contain" "$new"
installed "$old"
refused "a build with uncommitted changes" "changes that are not committed" "$mid changed"
push "$mid changed" --allow-older || fail "--allow-older for a changed build was refused"
push "$new" || fail "main over a changed build of an older commit was refused"
ok "a branch's build and one with uncommitted changes need --allow-older, and so does leaving a branch"

# --- installs without a commit, and ones that cannot be read ------------------------------------------------
rm -f "$app/build-commit"
FAKE_EXPECT=unmarked push "$mid" || fail "an install from before commits was refused"
refused "the push after it" "is newer than this package" "$old"
ok "an install without a commit is let through once"
installed "garbage"
refused "an unreadable commit file" "cannot be read" "$mid"
installed ""
refused "an empty commit file" "cannot be read" "$mid"
installed "$old"
if FAKE_READ_FAILS=1 push "$mid" --allow-older; then fail "a push went on without an answer from the machine"; fi
grep -q "could not read which build is installed" "$out" || fail "does not say that the machine gave no answer"
[ ! -s "$LOG" ] || fail "something was sent although the machine gave no answer"
ok "an unreadable commit is refused, and no answer is never taken for an empty machine"
for bad in "" "1.2.3"; do
    if push "$bad" --allow-older; then fail "a package that names no commit went through"; fi
    grep -q "does not name its commit" "$out" || fail "does not say that the package names no commit"
done
ok "a package that names no commit is never pushed"

# --- an install that was cut off counts as what the next one restores ---------------------------------------
installed "$new"
mv "$app" "$app.old"
refused "over a swap that was cut off" "is newer than this package" "$mid"
mv "$app.old" "$app"
mkdir -p "$app.rollback-1/files"
: > "$app.rollback-1/in-progress"
mv "$app/build-commit" "$app.rollback-1/files/"
refused "over an in-place install that was cut off" "is newer than this package" "$mid"
mkdir -p "$app"
printf 'dir\tx\r\nadded\tbuild-commit\r\n' > "$app.rollback-1/journal.txt"
rm "$app.rollback-1/files/build-commit"
printf '%s\n' "$new" > "$app/build-commit"
push "$mid" || grep -q "told something else: unmarked" "$out" || fail "an unfinished install over one without a commit"
grep -q "Installed on fakehost: unmarked" "$out" || fail "the commit an unfinished install had added was taken for the installed one"
rm -rf "$app.rollback-1"
ok "an install that was cut off counts as the build the next install restores"

# --- two at once: the older build waits for the lock and is judged by what is installed THEN ------------------
installed "$old"
cp -r "$repo" "$work/repo-b"
printf '%s\n' "$new" > "$work/repo-b/publish/win-x64/build-commit"
: > "$LOG"
FAKE_RSYNC_SECS=3 bash "$work/repo-b/scripts/push-windows.sh" --no-build fakehost > "$work/b.out" 2>&1 & b=$!; pids+=("$b")
for _ in $(seq 100); do [ -s "$LOG" ] && break; sleep 0.1; done
[ -s "$LOG" ] || fail "the first push never started: $(cat "$work/b.out")"
printf '%s\n' "$mid" > "$repo/publish/win-x64/build-commit"
if bash "$repo/scripts/push-windows.sh" --no-build fakehost > "$out" 2>&1; then fail "the older build went over the newer one"; fi
wait "$b" || fail "the push of the newer build failed: $(cat "$work/b.out")"
grep -q "Another push to fakehost" "$out" || fail "the older push did not wait for the lock"
grep -q "is newer than this package" "$out" || fail "the older push was refused for another reason"
now_installed "$new" "two pushes at once"
ok "an older build that waited for the lock is refused by what was installed meanwhile"

echo "all push-windows commit tests passed"
