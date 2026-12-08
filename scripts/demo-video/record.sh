#!/usr/bin/env bash
# Record one video end to end on THIS machine: fetch the engine, build the stack, record every
# segment, assemble (narration, captions, logo), then deliver the finished files and drop the raw
# takes. Normally run on a fleet runner through fleet.sh; works on any host with the requirements
# in README.md.
#
#   scripts/demo-video/record.sh survival                    # record + assemble + deliver
#   scripts/demo-video/record.sh survival --only=detach      # re-record one segment, re-assemble
#   scripts/demo-video/record.sh survival --assemble-only    # re-cut from kept takes (KEEP_TAKES=1 earlier)
#   scripts/demo-video/record.sh powershell/objects          # a demo in a subdirectory
#
# Env: BEAGLE_DEMO_DELIVER (default scripts/demo-video/out/deliver) — <name>/ under it gets
#      <name>.webm, <name>.vtt, <name>-poster.webp, <name>-demo.webp, <name>.timing.txt
#      KEEP_TAKES=1 — keep out/.work (raw takes, mezzanines) for --only / --assemble-only
#      POSTER_AT=<sec> — where the poster still is taken (default: the demo's "poster" key, else 6)
#      BEAGLE_DEMO_SKIP_PREPARE=1 — skip the build (it is incremental, but not free)
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
demo_arg="${1:?usage: record.sh <demo-dir> [engine flags]}"; shift
demo="$here/${demo_arg%/}"
[ -f "$demo/demo.json" ] || { echo "no $demo/demo.json" >&2; exit 2; }
name=$(node -e "console.log(require(process.argv[1]).name)" "$demo/demo.json")
deliver="${BEAGLE_DEMO_DELIVER:-$here/out/deliver}/$name"
port="${BEAGLE_DEMO_FRONTEND_PORT:-5373}"

engine=$("$here/fetch-engine.sh")

# One stack per port per machine: a second recording here waits rather than colliding on it.
exec 8>"${TMPDIR:-/tmp}/bt-demo-stack-$port.lock"
if ! flock -n 8; then echo "[record] another recording holds port $port; waiting" >&2; flock 8; fi

assemble_only=0
for a in "$@"; do [ "$a" = "--assemble-only" ] && assemble_only=1; done
if [ "$assemble_only" = 0 ] && [ "${BEAGLE_DEMO_SKIP_PREPARE:-}" != 1 ]; then
  node "$here/start-demo-stack.mjs" --prepare
fi

echo "[record] $name: engine $engine" >&2
(cd "$engine" && node engine/demo.mjs "$demo" "$@")

src="$demo/out/$name.webm"
[ -f "$src" ] || { echo "[record] no $src after assembly" >&2; exit 1; }
mkdir -p "$deliver"
cp "$src" "$deliver/$name.webm"
for vtt in "$demo/out/$name.webm.vtt" "$demo/out/$name.vtt"; do [ -f "$vtt" ] && cp "$vtt" "$deliver/$name.vtt" && break; done
[ -f "$demo/out/$name.timing.txt" ] && cp "$demo/out/$name.timing.txt" "$deliver/"
at="${POSTER_AT:-$(node -e "console.log(require(process.argv[1]).poster ?? 6)" "$demo/demo.json")}"
ffmpeg -y -v error -ss "$at" -i "$src" -frames:v 1 -vf scale=960:-1 "$deliver/$name-poster.webp"
# README animation: loops like a gif; 8 fps at 720 wide keeps it README-sized.
ffmpeg -y -v error -i "$src" -vf "fps=8,scale=720:-1:flags=lanczos" -loop 0 \
  -c:v libwebp -quality 70 -compression_level 6 "$deliver/$name-demo.webp"
dur=$(ffprobe -v error -show_entries format=duration -of csv=p=0 "$deliver/$name.webm")

# Bounded storage: the takes and mezzanines are only needed to re-cut. The voice cache stays
# (small, and a re-render then reuses the approved read).
if [ "${KEEP_TAKES:-}" != 1 ]; then
  find "$demo/out/.work" -mindepth 1 -maxdepth 1 ! -name cache -exec rm -rf {} + 2>/dev/null || true
fi
rm -f "$src"
ls -la "$deliver"
echo "DELIVERED host=$(hostname) dir=$deliver duration=${dur%.*}s"
