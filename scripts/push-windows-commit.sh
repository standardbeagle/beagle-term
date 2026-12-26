# Sourced by push-windows.sh: a push never takes a machine back to an older build by accident.
#
#   push_commit_package <package>              # sets PC_COMMIT and PC_CHANGED from the package; 1 = it names none
#   push_commit_on_main                        # 0 = the package is a commit of main, built as committed
#   push_commit_installed <host> <profile>     # sets PC_INSTALLED: a commit, `none`, `unmarked` or `unreadable`; 1 = no answer
#   push_commit_follows                        # 0 = what is installed is the package's commit or an ancestor of it
#
# A deploy builds for minutes. Another one can start later from a newer commit and install first; the first
# would then put its older build over it. So the build carries its commit (build.sh, publish-windows.ps1:
# `build-commit` beside BeagleTerm.exe), and the push compares it with the installed one while it HOLDS the
# machine's lock: read any earlier, the answer can change before the install. The install itself is told what was
# compared and stops when something else is there by then. The state model is docs/states/push-windows-order.md.
#
# `build-commit` is one line: the full commit, and ` changed` after it when the checkout differed from it.
#
# Main is asked for at most once per push, and only when this checkout cannot answer: a fleet runner's
# checkout has no remote at all, so it is asked at PUSH_COMMIT_MAIN_URL. No local branch moves. A shallow checkout
# gets its missing history with it: commits before its boundary are otherwise unknown, or without their ancestors.

PUSH_COMMIT_FILE="build-commit"
PUSH_COMMIT_MAIN_URL="${BEAGLE_PUSH_MAIN_URL:-https://github.com/standardbeagle/beagle-term.git}"
PC_COMMIT=""; PC_CHANGED=0; PC_INSTALLED=""; PC_MAIN=""; PC_ASKED=0

pc_git() { git -C "$REPO_ROOT" "$@"; }
pc_known() { pc_git cat-file -e "$1^{commit}" 2>/dev/null; }
pc_ancestor() { pc_known "$1" && pc_known "$2" && pc_git merge-base --is-ancestor "$1" "$2"; }
pc_shallow() { [ "$(pc_git rev-parse --is-shallow-repository)" = true ]; }
pc_valid() { [[ "$1" =~ ^[0-9a-f]{40}$ ]]; }

# Fetches main, once per push. Fails when it was already asked or cannot be reached.
pc_ask_main() {
    local from="$PUSH_COMMIT_MAIN_URL" limit=120 deepen=()
    [ "$PC_ASKED" = 0 ] || return 1
    PC_ASKED=1
    if pc_git remote get-url origin >/dev/null 2>&1; then from=origin; fi
    if pc_shallow; then limit=600; deepen=(--unshallow); fi
    if ! GIT_TERMINAL_PROMPT=0 GIT_SSH_COMMAND="${GIT_SSH_COMMAND:-ssh -o BatchMode=yes}" \
        timeout "$limit" git -C "$REPO_ROOT" fetch --quiet --no-tags ${deepen[@]+"${deepen[@]}"} "$from" refs/heads/main; then
        echo "WARNING: could not fetch main from $from" >&2
        return 1
    fi
    PC_MAIN="$(pc_git rev-parse --verify --quiet FETCH_HEAD)"
}

push_commit_package() {
    local line=""
    PC_COMMIT=""; PC_CHANGED=0
    if [ -f "$1/$PUSH_COMMIT_FILE" ]; then IFS= read -r line < "$1/$PUSH_COMMIT_FILE" || true; fi
    if [ "${line% changed}" != "$line" ]; then PC_CHANGED=1; line="${line% changed}"; fi
    pc_valid "$line" || return 1
    PC_COMMIT="$line"
}

push_commit_on_main() {
    [ "$PC_CHANGED" = 0 ] || return 1
    PC_MAIN="${PC_MAIN:-$(pc_git rev-parse --verify --quiet refs/remotes/origin/main || true)}"
    if [ -n "$PC_MAIN" ] && pc_ancestor "$PC_COMMIT" "$PC_MAIN"; then return 0; fi
    pc_ask_main && pc_ancestor "$PC_COMMIT" "$PC_MAIN"
}

# An install that was cut off is put back by the next one before anything else (install-windows.ps1), so what
# counts as installed is what that restores: the .old directory when there is no install, and for an unfinished
# in-place install the commit file it had moved away, or none when it had added one.
push_commit_installed() {
    local host="$1" profile="$2" answer line
    PC_INSTALLED=""
    answer=$(ssh -o BatchMode=yes "$host" "
[ -d '$profile' ] || exit 1
app='$profile/.local/opt/beagle-term'
file=\"\$app/$PUSH_COMMIT_FILE\"
if [ ! -d \"\$app\" ] && [ -d \"\$app.old\" ]; then app=\"\$app.old\"; file=\"\$app/$PUSH_COMMIT_FILE\"; fi
for r in \"\$app\".rollback-*; do
    [ -e \"\$r/in-progress\" ] || continue
    if [ -e \"\$r/files/$PUSH_COMMIT_FILE\" ] || tr -d '\r' < \"\$r/journal.txt\" | grep -qx \"added.$PUSH_COMMIT_FILE\"; then
        file=\"\$r/files/$PUSH_COMMIT_FILE\"
    fi
done
if [ ! -d \"\$app\" ]; then echo 'INSTALLED none'
elif [ ! -e \"\$file\" ]; then echo 'INSTALLED unmarked'
else line=\$(head -n 1 \"\$file\") && printf 'INSTALLED %s\n' \"\$line\" || echo 'INSTALLED unreadable'; fi") || return 1
    line=$(printf '%s\n' "$answer" | tr -d '\r' | sed -n 's/^INSTALLED //p' | tail -n 1)
    line="${line% changed}"
    case "$line" in
        none|unmarked) PC_INSTALLED="$line" ;;
        *) if pc_valid "$line"; then PC_INSTALLED="$line"
           elif printf '%s\n' "$answer" | grep -q '^INSTALLED'; then PC_INSTALLED=unreadable
           else return 1; fi ;;
    esac
}

push_commit_follows() {
    case "$PC_INSTALLED" in
        none|unmarked) return 0 ;;
        unreadable) return 1 ;;
    esac
    [ "$PC_INSTALLED" != "$PC_COMMIT" ] || return 0
    if ! pc_known "$PC_INSTALLED" || pc_shallow; then
        pc_ancestor "$PC_INSTALLED" "$PC_COMMIT" || pc_ask_main || true
    fi
    pc_ancestor "$PC_INSTALLED" "$PC_COMMIT"
}
