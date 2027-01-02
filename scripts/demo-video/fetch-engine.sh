#!/usr/bin/env bash
# Print the path of an agnt demo-engine checkout (the directory holding engine/demo.mjs), fetching
# it first if needed. The engine is agnt's scripted demo engine, from github.com/standardbeagle/agnt
# (public); only site/screenshots/{engine,assets,filmcut} are checked out, plus Playwright next to them.
# filmcut is the program that cuts the film. It is built here, once per pin, when a recording asks for it.
#
#   engine=$(scripts/demo-video/fetch-engine.sh)        # cached under ~/.cache/bt-demo-engine/<ref>
#   scripts/demo-video/fetch-engine.sh --film           # with filmcut built, at <engine>/filmcut/target/release/filmcut
#   scripts/demo-video/fetch-engine.sh --source         # the code only, no Playwright: enough for the voice
#   AGNT_ENGINE_DIR=~/work/core/agnt/site/screenshots   # use a local checkout instead (must have playwright resolvable)
#   AGNT_ENGINE_REF=<commit>                            # another engine version (default: pinned below)
#
# Older cached refs are removed when a new one is fetched, except one that a recording uses: record.sh holds a shared lock
# on its engine's .source until it ends.
set -euo pipefail
if [ -n "${AGNT_ENGINE_DIR:-}" ]; then echo "$AGNT_ENGINE_DIR"; exit 0; fi

# Pinned: a recording should not change because the engine moved on. Bump on purpose.
ref="${AGNT_ENGINE_REF:-64d8380c853da823c064273a061ee0bfd996a6f6}"
pw_version="${AGNT_ENGINE_PLAYWRIGHT:-1.65.2}"
ready=.ready; film=""
case "${1:-}" in --source) ready=.source ;; --film) film=1 ;; esac
cache="${XDG_CACHE_HOME:-$HOME/.cache}/bt-demo-engine"
dir="$cache/$ref"
eng="$dir/site/screenshots"
filmcut="$eng/filmcut/target/release/filmcut"   # where the engine looks for it

fetch() {   # fetch <limit> <command>...
  local limit=$1; shift
  timeout --kill-after=10s "$limit" "$@" >&2 || { echo "[fetch-engine] failed, or took longer than $limit: $*" >&2; exit 1; }
}
film_ready() {   # the program is there and starts: a library it links can go with an upgrade of the system
  local code=0
  "$filmcut" >/dev/null 2>&1 </dev/null || code=$?
  [ "$code" -lt 126 ]
}
can_build_film() {   # say everything that is missing at once, before anything is fetched or built
  local missing=() need
  command -v cargo >/dev/null || missing+=(cargo)
  if command -v cc >/dev/null; then
    for need in libvpx-dev:vpx/vpx_encoder.h libopus-dev:opus/opus.h libturbojpeg0-dev:turbojpeg.h; do
      cc -E -include "${need#*:}" -x c /dev/null >/dev/null 2>&1 || missing+=("${need%%:*}")
    done
  else missing+=("a C compiler"); fi
  [ ${#missing[@]} = 0 ] || { printf '[fetch-engine] filmcut, which makes the film, cannot be built here. Missing:%s (deploy-build-deps.sh in dev-setup installs the libraries)\n' \
    "$(printf ' %s,' "${missing[@]}" | sed 's/,$//')" >&2; exit 1; }
}
if [ ! -f "$eng/.source" ] || [ ! -f "$eng/$ready" ] || { [ -n "$film" ] && ! film_ready; }; then
  [ -z "$film" ] || film_ready || can_build_film
  mkdir -p "$cache"
  exec 9>"$cache/.lock"                   # two recordings on one host fetch once
  flock -w 1800 9 || { echo "[fetch-engine] another recording was still fetching after 30 minutes ($cache/.lock)" >&2; exit 1; }
  if [ ! -f "$eng/.source" ]; then
    rm -rf "$dir"
    echo "[fetch-engine] agnt@${ref:0:10} -> $dir" >&2
    fetch 5m git clone -q --filter=blob:none --no-checkout https://github.com/standardbeagle/agnt.git "$dir"
    fetch 5m git -C "$dir" sparse-checkout set --no-cone /site/screenshots/engine/ /site/screenshots/assets/ /site/screenshots/filmcut/
    fetch 5m git -C "$dir" checkout -q "$ref"
    touch "$eng/.source"
    # Drop every other cached ref that no recording holds. One that is held goes with the next fetch.
    for old in "$cache"/*/; do
      [ "${old%/}" != "$dir" ] || continue
      held="${old}site/screenshots/.source"; [ -f "$held" ] || held=/dev/null   # never fetched whole: nobody can hold it
      if flock -n "$held" rm -rf "$old"; then :; else echo "[fetch-engine] in use, so kept: $old" >&2; fi
    done
  fi
  if [ ! -f "$eng/$ready" ]; then
    (cd "$eng"; echo '{"name":"bt-demo-engine","private":true}' > package.json
      fetch 5m npm install --silent --no-audit --no-fund "playwright@$pw_version"
      fetch 10m npx --yes playwright install chromium)
    touch "$eng/.ready"
  fi
  if [ -n "$film" ] && ! film_ready; then
    [ -f "$eng/filmcut/Cargo.toml" ] || { echo "[fetch-engine] agnt@${ref:0:10} has no filmcut: set AGNT_DEMO_RENDERER=ffmpeg for it" >&2; exit 1; }
    # In a copy outside the clone: cargo asks git about the folder, and fails in a partial clone ("Failed to update the excludes stack").
    build="$cache/.filmcut-build"
    rm -rf "$build"; cp -r "$eng/filmcut" "$build"
    echo "[fetch-engine] building filmcut" >&2
    (cd "$build"; fetch 10m cargo build --release --locked --target-dir "$build/target")
    mkdir -p "$(dirname "$filmcut")"
    cp "$build/target/release/filmcut" "$filmcut.new"; mv "$filmcut.new" "$filmcut"
    rm -rf "$build"
    film_ready || { echo "[fetch-engine] filmcut was built but does not start: $filmcut" >&2; exit 1; }
  fi
fi
echo "$eng"
