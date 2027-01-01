#!/usr/bin/env bash
# Record one video end to end on THIS machine: fetch the engine, build the stack, record every
# segment, assemble (narration, captions, logo), then deliver the finished files and drop the raw
# takes. Normally run on a fleet runner through fleet.sh; works on any host with the requirements
# in README.md.
#
#   scripts/demo-video/record.sh close-the-window                    # record + assemble + deliver
#   scripts/demo-video/record.sh close-the-window --only=window      # re-record one segment, re-assemble
#   scripts/demo-video/record.sh close-the-window --assemble-only    # re-cut from kept takes (KEEP_TAKES=1 earlier)
#   scripts/demo-video/record.sh powershell/objects          # a demo in a subdirectory
#
# Env: BEAGLE_DEMO_DELIVER (default scripts/demo-video/out/deliver) — <name>/ under it gets
#      <name>.webm, <name>.mp4, <name>.vtt, <name>-poster.webp, <name>-demo.webp, <name>.timing.txt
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

engine=$("$here/fetch-engine.sh")

# A port (and container) of this run's own: two recordings on one machine never collide.
. "$here/lib/port.sh"
claim_demo_port
run_dir=$(node "$here/lib/run-spec.mjs" "$demo" "$BEAGLE_DEMO_FRONTEND_PORT")

# The narration, spoken beforehand where the key is (lib/voice.mjs): .voice/ is what fleet.sh shipped,
# out/voice/ what was spoken on this machine. Without a key the engine reads the cache only, and a line
# that is not in it stops the recording instead of leaving a gap.
voice="$here/.voice/${demo_arg%/}"; [ -d "$voice" ] || voice="$here/out/voice/${demo_arg%/}/cache"
[ -d "$voice" ] || { echo "[record] no voice for $demo_arg: run lib/voice.mjs $demo_arg first" >&2; exit 1; }
mkdir -p "$run_dir/out/.work/cache"
cp -n "$voice"/* "$run_dir/out/.work/cache/"
export MINIMAX_API_KEY="${MINIMAX_API_KEY:-cache-only}"

assemble_only=0
for a in "$@"; do [ "$a" = "--assemble-only" ] && assemble_only=1; done
# A demo that connects to an SSH/WSL host says so ("remotePayloads": true): the prepare step then
# also publishes the session-server payloads that host is deployed from.
if [ "$(node -e "console.log(require(process.argv[1]).remotePayloads === true)" "$demo/demo.json")" = true ]; then
  export BEAGLE_DEMO_REMOTE=1
fi
if [ "$assemble_only" = 0 ] && [ "${BEAGLE_DEMO_SKIP_PREPARE:-}" != 1 ]; then
  # The demo's upstream prepares itself (start-demo-stack.mjs, or lib/ssh-host.mjs around it): slow setup
  # belongs here, because the engine gives a starting upstream only a short wait for the frontend.
  node "$(node -p 'require(process.argv[1]).setup.upstream' "$run_dir/demo.json")" --prepare
fi

# The engine's final mux hangs (ffmpeg spinning at full CPU, forever) when a demo has a caption band
# but no narration line says the product name: the band's wordmark then feeds a looped image into a
# nullsink that never ends. Refuse that up front rather than holding a runner for hours.
node -e '
  const s = JSON.parse(require("fs").readFileSync(process.argv[1], "utf8"));
  const name = (s.cardBrand && s.cardBrand.name) || "";
  const lines = ((s.narration || {}).segments || []).map((l) => l.text || "");
  if (s.captionBand && s.wordmark !== false && name && lines.length && !lines.some((t) => t.includes(name))) {
    console.error(`[record] no narration line says "${name}": the engine would hang on the band wordmark; say it once, or set "wordmark": false`);
    process.exit(1);
  }' "$run_dir/demo.json"

echo "[record] $name: engine $engine" >&2
# A bound on the whole take: a good one is minutes; anything near this is a hang, not a slow encode.
(cd "$engine" && timeout --kill-after=30s "${BEAGLE_DEMO_TAKE_TIMEOUT:-35m}" node engine/demo.mjs "$run_dir" "$@")

out="$run_dir/out"
src="$out/$name.webm"
[ -f "$src" ] || { echo "[record] no $src after assembly" >&2; exit 1; }
mkdir -p "$deliver"
# ffmpeg 8 keeps the screenshots' full colour range, ffmpeg 6 does not. Every film leaves here in the
# limited range that video uses, whichever runner made it.
if [ "$(ffprobe -v error -select_streams v:0 -show_entries stream=color_range -of csv=p=0 "$src")" = tv ]; then
  cp "$src" "$deliver/$name.webm"
else
  ffmpeg -y -v error -i "$src" -vf scale=in_range=pc:out_range=tv,format=yuv420p -color_range tv \
    -c:v libvpx-vp9 -crf 24 -b:v 0 -deadline good -cpu-used 3 -row-mt 1 -c:a copy "$deliver/$name.webm"
fi
# The same film for browsers that do not play the WebM; faststart puts the index first, so it starts before it is loaded.
ffmpeg -y -v error -i "$deliver/$name.webm" -c:v libx264 -preset slow -crf 20 -pix_fmt yuv420p -c:a aac -b:a 160k \
  -movflags +faststart "$deliver/$name.mp4"
for vtt in "$out/$name.webm.vtt" "$out/$name.vtt"; do [ -f "$vtt" ] && cp "$vtt" "$deliver/$name.vtt" && break; done
[ -f "$out/$name.timing.txt" ] && cp "$out/$name.timing.txt" "$deliver/"
at="${POSTER_AT:-$(node -e "console.log(require(process.argv[1]).poster ?? 6)" "$demo/demo.json")}"
ffmpeg -y -v error -ss "$at" -i "$src" -frames:v 1 -vf scale=960:-1 "$deliver/$name-poster.webp"
# README animation: loops like a gif; 8 fps at 720 wide keeps it README-sized.
ffmpeg -y -v error -i "$src" -vf "fps=8,scale=720:-1:flags=lanczos" -loop 0 \
  -c:v libwebp -quality 70 -compression_level 6 "$deliver/$name-demo.webp"
dur=$(ffprobe -v error -show_entries format=duration -of csv=p=0 "$deliver/$name.webm")

# Bounded storage: the takes and mezzanines are only needed to re-cut. The voice cache stays
# (small, and a re-render then reuses the approved read).
if [ "${KEEP_TAKES:-}" != 1 ]; then
  find "$out/.work" -mindepth 1 -maxdepth 1 ! -name cache -exec rm -rf {} + 2>/dev/null || true
fi
rm -f "$src"
ls -la "$deliver"
echo "DELIVERED host=$(hostname) dir=$deliver duration=${dur%.*}s"
