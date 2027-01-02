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
#      BEAGLE_DEMO_SUMMIT=1 — afterwards have the summit panel score how the film was made (summit-review.sh);
#      "collect" only gathers the evidence for it, which is what fleet.sh asks of a runner
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
demo_arg="${1:?usage: record.sh <demo-dir> [engine flags]}"; shift
demo="$here/${demo_arg%/}"
[ -f "$demo/demo.json" ] || { echo "no $demo/demo.json" >&2; exit 2; }
name=$(node -e "console.log(require(process.argv[1]).name)" "$demo/demo.json")
deliver="${BEAGLE_DEMO_DELIVER:-$here/out/deliver}/$name"

# The evidence for the review: when each stage began, what it used (lib/evidence.py), and every call of ffmpeg and
# filmcut, which the links in bin/ write down. Without BEAGLE_DEMO_SUMMIT, stage does nothing and the rest is left out.
evidence=""; stage() { :; }
if [ -n "${BEAGLE_DEMO_SUMMIT:-}" ] && ! command -v python3 >/dev/null; then
  echo "[record] no python3: recording without evidence for the review" >&2
elif [ -n "${BEAGLE_DEMO_SUMMIT:-}" ]; then
  load=$(cut -d' ' -f1 /proc/loadavg)
  evidence="$here/out/summit/$name"
  rm -rf "$evidence"; mkdir -p "$evidence/bin"
  ln -s "$here/lib/evidence.py" "$evidence/bin/ffmpeg"; ln -s "$here/lib/evidence.py" "$evidence/bin/ffprobe"
  export BEAGLE_DEMO_EVIDENCE="$evidence" PATH="$evidence/bin:$PATH"
  if [ -n "${AGNT_FILMCUT:-}" ]; then
    export BEAGLE_DEMO_FILMCUT="$AGNT_FILMCUT" AGNT_FILMCUT="$evidence/bin/filmcut"; ln -s "$here/lib/evidence.py" "$AGNT_FILMCUT"
  fi
  stage() { printf '%s\t%s\n' "$(date +%s.%N)" "$1" >> "$evidence/stages.tsv" || true; }
fi
stage "fetch the engine"
engine=$("$here/fetch-engine.sh")

# A port (and container) of this run's own: two recordings on one machine never collide.
. "$here/lib/port.sh"
claim_demo_port
run_dir=$(node "$here/lib/run-spec.mjs" "$demo" "$BEAGLE_DEMO_FRONTEND_PORT")
if [ -n "$evidence" ]; then
  python3 "$here/lib/evidence.py" sample "$evidence" "$BEAGLE_DEMO_FRONTEND_PORT" 8>&- &
  sampler=$!
  stop_sampler() { kill "$sampler" 2>/dev/null || true; wait "$sampler" 2>/dev/null || true; }
  trap stop_sampler EXIT   # a failed recording, too
fi

# The narration, spoken beforehand where the key is (lib/voice.mjs): BEAGLE_DEMO_VOICE is the folder fleet.sh shipped,
# out/voice/ what was spoken on this machine. Without a key the engine reads the cache only, and a line
# that is not in it stops the recording instead of leaving a gap.
voice="$here/${BEAGLE_DEMO_VOICE:-.voice}/${demo_arg%/}"; [ -d "$voice" ] || voice="$here/out/voice/${demo_arg%/}/cache"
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
  stage "prepare (build)"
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
take() { (cd "$engine" && timeout --kill-after=30s "${BEAGLE_DEMO_TAKE_TIMEOUT:-35m}" node engine/demo.mjs "$run_dir" "$@"); }
stage "start the app"
if [ -z "$evidence" ]; then take "$@"
else
  take "$@" | while IFS= read -r line; do   # the engine says when it goes from one part to the next
    printf '%s\n' "$line"
    case $line in "segment "*) stage "record $(cut -d' ' -f2 <<<"$line")" ;; "  recorded "*) stage "assemble" ;; esac
  done
fi

out="$run_dir/out"
src="$out/$name.webm"
[ -f "$src" ] || { echo "[record] no $src after assembly" >&2; exit 1; }
mkdir -p "$deliver"
stage "write the WebM and MP4"
"$here/lib/deliver-video.sh" "$src" "$deliver/$name"
for vtt in "$out/$name.webm.vtt" "$out/$name.vtt"; do [ -f "$vtt" ] && cp "$vtt" "$deliver/$name.vtt" && break; done
[ -f "$out/$name.timing.txt" ] && cp "$out/$name.timing.txt" "$deliver/"
at="${POSTER_AT:-$(node -e "console.log(require(process.argv[1]).poster ?? 6)" "$demo/demo.json")}"
stage "poster and animation"
ffmpeg -y -v error -ss "$at" -i "$src" -frames:v 1 -vf scale=960:-1 "$deliver/$name-poster.webp"
# README animation: loops like a gif; 8 fps at 720 wide keeps it README-sized.
ffmpeg -y -v error -i "$src" -vf "fps=8,scale=720:-1:flags=lanczos" -loop 0 \
  -c:v libwebp -quality 70 -compression_level 6 "$deliver/$name-demo.webp"
dur=$(ffprobe -v error -show_entries format=duration -of csv=p=0 "$deliver/$name.webm")
stage "end"

# Bounded storage: the takes and mezzanines are only needed to re-cut. The voice cache stays
# (small, and a re-render then reuses the approved read).
if [ "${KEEP_TAKES:-}" != 1 ]; then
  find "$out/.work" -mindepth 1 -maxdepth 1 ! -name cache -exec rm -rf {} + 2>/dev/null || true
fi
rm -f "$src"
ls -la "$deliver"
echo "DELIVERED host=$(hostname) dir=$deliver duration=${dur%.*}s"
if [ -n "$evidence" ]; then
  stop_sampler
  rm -rf "$evidence/bin"
  printf '{"film": "%s", "filmSeconds": %s, "cores": %s, "memMb": %s, "machineCores": %s, "load": %s, "renderer": "%s", "engine": "%s"}\n' "$name" "${dur%.*}" \
    "${FLEET_RUN_CORES:-null}" "${FLEET_RUN_MEM_MB:-null}" "$(nproc --all)" "$load" "${AGNT_DEMO_RENDERER:-the default of the engine}" "$engine" > "$evidence/booking.json"
  echo "EVIDENCE film=$name dir=$evidence"
  [ "$BEAGLE_DEMO_SUMMIT" = collect ] || "$here/summit-review.sh" "$evidence" || true
fi
