#!/usr/bin/env bash
# Print the path of an agnt demo-engine checkout (the directory holding engine/demo.mjs), fetching
# it first if needed. The engine is agnt's scripted demo engine, from github.com/standardbeagle/agnt
# (public); only site/screenshots/{engine,assets} are checked out, plus Playwright next to them.
#
#   engine=$(scripts/demo-video/fetch-engine.sh)        # cached under ~/.cache/bt-demo-engine/<ref>
#   scripts/demo-video/fetch-engine.sh --source         # the code only, no Playwright: enough for the voice
#   AGNT_ENGINE_DIR=~/work/core/agnt/site/screenshots   # use a local checkout instead (must have playwright resolvable)
#   AGNT_ENGINE_REF=<commit>                            # another engine version (default: pinned below)
#
# Older cached refs are removed when a new one is fetched, so the cache holds one engine.
set -euo pipefail
if [ -n "${AGNT_ENGINE_DIR:-}" ]; then echo "$AGNT_ENGINE_DIR"; exit 0; fi

# Pinned: a recording should not change because the engine moved on. Bump on purpose.
ref="${AGNT_ENGINE_REF:-d984d0b85812e53b321eddba174adeebb16a12e3}"
pw_version="${AGNT_ENGINE_PLAYWRIGHT:-1.65.2}"
ready=.ready; [ "${1:-}" = --source ] && ready=.source
cache="${XDG_CACHE_HOME:-$HOME/.cache}/bt-demo-engine"
dir="$cache/$ref"
eng="$dir/site/screenshots"

if [ ! -f "$eng/$ready" ]; then
  mkdir -p "$cache"
  exec 9>"$cache/.lock"; flock 9          # two recordings on one host fetch once
  if [ ! -f "$eng/.source" ]; then
    rm -rf "$dir"
    echo "[fetch-engine] agnt@${ref:0:10} -> $dir" >&2
    git clone -q --filter=blob:none --no-checkout https://github.com/standardbeagle/agnt.git "$dir" >&2
    git -C "$dir" sparse-checkout set --no-cone /site/screenshots/engine/ /site/screenshots/assets/ >&2
    git -C "$dir" checkout -q "$ref" >&2
    touch "$eng/.source"
    # One engine at a time: drop every other cached ref.
    for old in "$cache"/*/; do [ "${old%/}" = "$dir" ] || rm -rf "$old"; done
  fi
  if [ ! -f "$eng/$ready" ]; then
    (cd "$eng" && echo '{"name":"bt-demo-engine","private":true}' > package.json \
      && npm install --silent --no-audit --no-fund "playwright@$pw_version" >&2 \
      && npx --yes playwright install chromium >&2)
    touch "$eng/.ready"
  fi
fi
echo "$eng"
