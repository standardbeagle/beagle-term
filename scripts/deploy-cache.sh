# Sourced by build.sh: reuse a built output when nothing that goes into it changed.
#
# Off unless BEAGLE_BUILD_CACHE names a directory (push-windows.sh does; releases never do).
# An entry is <cache>/<kind>/<key>/{files/,MANIFEST}. The key is the content of every input file (tracked
# or not, so an edit that was never committed counts) plus the settings passed in. A restore copies the
# files out and checks every one against the manifest; anything else is a miss. Only the newest
# DEPLOY_CACHE_KEEP entries of a kind are kept.

DEPLOY_CACHE_KEEP="${DEPLOY_CACHE_KEEP:-3}"

# What goes into the Linux session server payloads. scripts/tests/deploy-cache.test.sh follows the
# projects' references and fails when one leaves this list.
DEPLOY_PAYLOAD_INPUTS=(
    src/BeagleTerm.SessionServer src/BeagleTerm.Capabilities src/BeagleTerm.Core src/BeagleTerm.Services
    src/BeagleTerm.PtyHost src/BeagleTerm.Tbl third_party/XTerm.NET src/BeagleTerm.Frontend/terminal-identity.json
    docs/privacy/telemetry-schema.v1.json tools/bctl NOTICE
    Precompile.targets Directory.Build.props Directory.Build.targets Directory.Packages.props global.json nuget.config .editorconfig
    scripts/build.sh scripts/deploy-cache.sh
)
# What goes into the frontend bundle (changelog.json is rewritten from git on every build).
DEPLOY_FRONTEND_INPUTS=(src/BeagleTerm.Frontend scripts/build.sh scripts/deploy-cache.sh)

# deploy_cache_key [setting...] -- <input path...>   (paths relative to REPO_ROOT)
deploy_cache_key() {
    local settings=()
    while [ "$#" -gt 0 ] && [ "$1" != -- ]; do settings+=("$1"); shift; done
    shift
    {
        printf 'setting %s\n' ${settings[@]+"${settings[@]}"}
        (cd "$REPO_ROOT" && git ls-files -z --cached --others --exclude-standard -- "$@" |
            LC_ALL=C sort -zu |
            while IFS= read -r -d '' f; do if [ -f "$f" ]; then printf '%s\0' "$f"; fi; done |
            xargs -0 -r sha256sum)
    } | sha256sum | cut -d' ' -f1
}

# deploy_cache_restore <kind> <key> <dest>: 0 and <dest> holds exactly the stored files; else 1.
deploy_cache_restore() {
    [ -n "${BEAGLE_BUILD_CACHE:-}" ] || return 1
    local entry="$BEAGLE_BUILD_CACHE/$1/$2" dest="$3"
    [ -f "$entry/MANIFEST" ] || return 1
    rm -rf "$dest" && mkdir -p "$dest" || return 1
    if cp -a "$entry/files/." "$dest/" &&
        (cd "$dest" && sha256sum --check --quiet "$entry/MANIFEST" >/dev/null 2>&1) &&
        [ "$(find "$dest" -type f | wc -l)" = "$(wc -l < "$entry/MANIFEST")" ]; then
        touch "$entry"
        return 0
    fi
    echo "WARNING: the cached $1 output $2 is damaged; building it again" >&2
    rm -rf "$entry" "$dest"
    return 1
}

# deploy_cache_store <kind> <key> <src>: never fails the build (a full disk costs the next build time only).
deploy_cache_store() {
    [ -n "${BEAGLE_BUILD_CACHE:-}" ] || return 0
    local dir="$BEAGLE_BUILD_CACHE/$1" tmp
    mkdir -p "$dir" && tmp="$(mktemp -d "$dir/.tmp.XXXXXX")" || { echo "WARNING: cannot write the build cache $dir" >&2; return 0; }
    if mkdir "$tmp/files" && cp -a "$3/." "$tmp/files/" &&
        (cd "$tmp/files" && find . -type f -print0 | xargs -0 -r sha256sum > ../MANIFEST); then
        rm -rf "${dir:?}/$2"
        mv -T "$tmp" "$dir/$2" 2>/dev/null || true
    else
        echo "WARNING: could not store the build output in $dir (disk full?)" >&2
    fi
    rm -rf "$tmp"
    # Newest first; drop the rest, and temp directories a killed build left a day ago.
    ls -1t "$dir" | tail -n +"$((DEPLOY_CACHE_KEEP + 1))" | while IFS= read -r old; do rm -rf "${dir:?}/$old"; done
    find "$dir" -maxdepth 1 -name '.tmp.*' -mmin +1440 -exec rm -rf {} + 2>/dev/null || true
    return 0
}

# deploy_stamp_content_times <dir>: give every file a modification time made from its content. A rebuild
# rewrites times on files whose bytes did not change; with these, rsync's size-and-time check skips exactly
# the unchanged files without reading a single one on the target (checksumming 460 MB over drvfs took 16 s).
deploy_stamp_content_times() {
    (cd "$1" && find . -type f -print0 | xargs -0 -r sha256sum -z |
        perl -0 -ne 'chomp; my ($h, $f) = /^([0-9a-f]{64}) [ *](.*)$/s or die "unreadable sum: $_\n";
            my $t = 1000000000 + hex(substr($h, 0, 8)) % 700000000; utime($t, $t, $f) == 1 or die "cannot set the time of $f: $!\n"')
}
