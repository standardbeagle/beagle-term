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
#      <name>.webm, <name>.mp4, <name>.vtt, <name>-poster.webp, <name>.timing.txt: all of them or none
#      KEEP_TAKES=1 — keep out/.work (raw takes, mezzanines) for --only / --assemble-only
#      POSTER_AT=<sec>, BEAGLE_DEMO_ANIMATION=1 — the poster's time; a README animation too, <name>-demo.webp (finish.sh)
#      BEAGLE_DEMO_TAKE_TIMEOUT (default 15m) — the limit of recording and assembling together
#      BEAGLE_DEMO_SKIP_PREPARE=1 — skip the build (it is incremental, but not free)
#      AGNT_DEMO_RENDERER=ffmpeg, AGNT_FILMCUT=<program> — make the film without filmcut, or with another build of it
#      BEAGLE_DEMO_SUMMIT=1 — afterwards have the summit panel score how the film was made (summit-review.sh);
#      "collect" only gathers the evidence for it, which is what fleet.sh asks of a runner
#
# A recording that fails names the stage, and keeps what it gathered in out/failed/<name>/ (out/summit/<name>/ with
# BEAGLE_DEMO_SUMMIT). Its raw takes go, unless KEEP_TAKES=1 or the run worked on takes kept earlier.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
demo_arg="${1:?usage: record.sh <demo-dir> [engine flags]}"; shift
demo_arg="${demo_arg%/}"; demo="$here/$demo_arg"
[ -f "$demo/demo.json" ] || { echo "no $demo/demo.json" >&2; exit 2; }
name=$(node -e "console.log(require(process.argv[1]).name)" "$demo/demo.json")
deliver="${BEAGLE_DEMO_DELIVER:-$here/out/deliver}/$name"
summit="${BEAGLE_DEMO_SUMMIT:-}"
if [ -n "$summit" ] && ! command -v python3 >/dev/null; then
  echo "[record] no python3: recording without evidence for the review" >&2; summit=""
fi
export AGNT_DEMO_RENDERER="${AGNT_DEMO_RENDERER:-filmcut}"; renderer="$AGNT_DEMO_RENDERER"
case $renderer in filmcut | ffmpeg) ;; *) echo "AGNT_DEMO_RENDERER is ffmpeg or filmcut, not '$renderer'" >&2; exit 2 ;; esac
assemble_only=""; recut=""
for a in "$@"; do case $a in --assemble-only) assemble_only=1; recut=1 ;; --only=*|--inspect*) recut=1 ;; esac; done

# When each stage began, by which a failure names its stage. With BEAGLE_DEMO_SUMMIT also what each stage used (lib/evidence.py)
# and every call of ffmpeg and filmcut, which the links in bin/ write down.
evidence="$here/out/failed/$name"; [ -z "$summit" ] || evidence="$here/out/summit/$name"
rm -rf "$evidence"; mkdir -p "$evidence"
load=$(cut -d' ' -f1 /proc/loadavg)
stage() { printf '%s\t%s\n' "$(date +%s.%N)" "$1" >> "$evidence/stages.tsv" || true; }
close_evidence() {   # close_evidence <length of the film in seconds, or null>
  if [ -n "$sampler" ]; then kill "$sampler" 2>/dev/null || true; wait "$sampler" 2>/dev/null || true; fi
  rm -rf "$evidence/bin"
  [ -z "$out" ] || cp "$out/.work/whole-report.json" "$evidence/filmcut.json" 2>/dev/null || true   # what filmcut says of its own cut
  printf '{"film": "%s", "filmSeconds": %s, "cores": %s, "memMb": %s, "machineCores": %s, "load": %s, "renderer": "%s", "engine": "%s"}\n' "$name" "$1" \
    "${FLEET_RUN_CORES:-null}" "${FLEET_RUN_MEM_MB:-null}" "$(nproc --all)" "$load" "$renderer" "$engine" > "$evidence/booking.json"
}
# Bounded storage: the takes and mezzanines are only needed to re-cut. The voice cache stays
# (small, and a re-render then reuses the approved read).
drop_takes() {
  find "$out/.work" -mindepth 1 -maxdepth 1 ! -name cache -exec rm -rf {} + 2>/dev/null || true
  rm -f "$out/$name".{webm,mp4} "$out/$name-poster.jpg"
}
delivered=""; engine=""; out=""; new=""; sampler=""
on_exit() {
  local code=$? failed_in why=""
  [ -z "$delivered" ] || return 0
  set +e
  failed_in=$(tail -n 1 "$evidence/stages.tsv" | cut -f2)
  stage failed
  case $code in 0) why="stopped from outside" ;; 124) why="out of time" ;; *) why="exit $code" ;; esac
  echo "[record] $name FAILED in the stage \"$failed_in\" ($why). What it gathered: $evidence" >&2
  [ -z "$new" ] || rm -rf "$new"
  if [ -n "$out" ]; then
    cp "$out/$name".timing.* "$evidence/" 2>/dev/null
  fi
  close_evidence null
  [ -z "$out" ] || [ "${KEEP_TAKES:-}" = 1 ] || [ -n "$recut" ] || drop_takes
}
trap on_exit EXIT
# Said at the start: fleet.sh then finds the evidence of a recording that was stopped from outside, too.
echo "EVIDENCE film=$name dir=$evidence"
stage "fetch the engine"
# The engine and the program that cuts the film, before the build: without them the build would be for nothing.
build_film=""; [ "$renderer" = ffmpeg ] || [ -n "${AGNT_FILMCUT:-}" ] || build_film=--film
while :; do   # held until this run ends, so that fetching another pin leaves it in place; again, if it went before we held it
  engine=$("$here/fetch-engine.sh" $build_film)
  [ -z "${AGNT_ENGINE_DIR:-}" ] || break
  if exec 7<"$engine/.source" && flock -s 7 && [ -f "$engine/.source" ]; then break; fi
done
if [ "$renderer" != ffmpeg ]; then
  AGNT_FILMCUT=$(realpath -m "${AGNT_FILMCUT:-$engine/filmcut/target/release/filmcut}"); export AGNT_FILMCUT   # the engine runs in another folder
  "$AGNT_FILMCUT" >/dev/null 2>&1 </dev/null && starts=0 || starts=$?   # without a command it ends with 1; 126 and up: it did not start
  [ "$starts" -lt 126 ] || { echo "[record] no filmcut that starts at $AGNT_FILMCUT: build it there, or name one with AGNT_FILMCUT" >&2; exit 1; }
fi
if [ -n "$summit" ]; then
  mkdir "$evidence/bin"
  ln -s "$here/lib/evidence.py" "$evidence/bin/ffmpeg"; ln -s "$here/lib/evidence.py" "$evidence/bin/ffprobe"
  export BEAGLE_DEMO_EVIDENCE="$evidence" PATH="$evidence/bin:$PATH"
  if [ "$renderer" != ffmpeg ]; then
    export BEAGLE_DEMO_FILMCUT="$AGNT_FILMCUT" AGNT_FILMCUT="$evidence/bin/filmcut"; ln -s "$here/lib/evidence.py" "$AGNT_FILMCUT"
  fi
fi

# A port (and container) of this run's own: two recordings on one machine never collide.
. "$here/lib/port.sh"
claim_demo_port
run_dir=$(node "$here/lib/run-spec.mjs" "$demo" "$BEAGLE_DEMO_FRONTEND_PORT")
out="$run_dir/out"
rm -f "$out/.work/whole-report.json"   # an earlier cut's; a run that fails before its own has none
if [ -n "$summit" ]; then
  python3 "$here/lib/evidence.py" sample "$evidence" "$BEAGLE_DEMO_FRONTEND_PORT" 7<&- 8>&- &
  sampler=$!
fi

# The narration, spoken beforehand where the key is (lib/voice.mjs): BEAGLE_DEMO_VOICE is the folder fleet.sh shipped,
# out/voice/ what was spoken on this machine. Without a key the engine reads the cache only, and a line
# that is not in it stops the recording instead of leaving a gap.
voice="$here/${BEAGLE_DEMO_VOICE:-.voice}/$demo_arg"; [ -d "$voice" ] || voice="$here/out/voice/$demo_arg/cache"
[ -d "$voice" ] || { echo "[record] no voice for $demo_arg: run lib/voice.mjs $demo_arg first" >&2; exit 1; }
mkdir -p "$out/.work/cache"
cp -n "$voice"/* "$out/.work/cache/"
export MINIMAX_API_KEY="${MINIMAX_API_KEY:-cache-only}"

# A demo that connects to an SSH/WSL host says so ("remotePayloads": true): the prepare step then
# also publishes the session-server payloads that host is deployed from.
if [ "$(node -e "console.log(String(require(process.argv[1]).remotePayloads === true))" "$demo/demo.json")" = true ]; then
  export BEAGLE_DEMO_REMOTE=1
fi
if [ -z "$assemble_only" ] && [ "${BEAGLE_DEMO_SKIP_PREPARE:-}" != 1 ]; then
  # The demo's upstream prepares itself (start-demo-stack.mjs, or lib/ssh-host.mjs around it): slow setup
  # belongs here, because the engine gives a starting upstream only a short wait for the frontend.
  stage "prepare (build)"
  # Each step of it is a stage of its own.
  BEAGLE_DEMO_STAGES="$evidence/stages.tsv" timeout --kill-after=30s 20m node "$(node -p 'require(process.argv[1]).setup.upstream' "$run_dir/demo.json")" --prepare
fi

echo "[record] $name: engine $engine" >&2
# What an earlier recording left here must not pass for this one's.
rm -f "$out/$name".{webm,mp4,webm.vtt,vtt} "$out/$name-poster.jpg" "$out/$name".timing.*
# A bound on the whole take: a film of 100 to 130 s needs about 4 minutes on a busy machine; anything near this is a hang, not a slow encode.
take() { (cd "$engine" && timeout --kill-after=30s "${BEAGLE_DEMO_TAKE_TIMEOUT:-15m}" node engine/demo.mjs "$run_dir" "$@"); }
if [ -n "$assemble_only" ]; then stage "assemble"; else stage "start the app"; fi
take "$@" | while IFS= read -r line; do   # the engine says when it goes from one part to the next
  printf '%s\n' "$line"
  printf '%s\t%s\n' "${EPOCHREALTIME/,/.}" "$line" >> "$evidence/engine.tsv" || true   # lib/evidence.py finds the parts of "assemble" in it
  case $line in "segment "*) stage "record $(cut -d' ' -f2 <<<"$line")" ;; "  recorded "*) stage "assemble" ;; esac
done

stage "check what the engine made"
vtt="$out/$name.webm.vtt"; [ -f "$vtt" ] || vtt="$out/$name.vtt"
for file in "$out/$name.webm" "$vtt" "$out/$name.timing.txt"; do
  [ -s "$file" ] || { echo "[record] the engine made no $file: nothing is delivered" >&2; exit 1; }
done
# Into a folder of this run's own (its port is), which takes the film's place once everything is in it.
new="$(dirname "$deliver")/.$name.new-$BEAGLE_DEMO_FRONTEND_PORT"
rm -rf "$new"; mkdir -p "$new"
cp "$vtt" "$new/$name.vtt"; cp "$out/$name.timing.txt" "$new/"
stage "write the WebM and MP4"
"$here/lib/deliver-video.sh" "$out/$name.webm" "$new/$name"
stage "poster"
picture="$out/$name-poster.jpg"; [ -f "$picture" ] || picture=""   # filmcut leaves one, the ffmpeg renderer does not
"$here/finish.sh" "$demo_arg" "$new" "$picture"
stage "check that the film is whole"
dur=$("$here/lib/check-film.sh" "$new/$name") || { echo "[record] the film is not whole: nothing is delivered" >&2; exit 1; }
rm -rf "$deliver"; mv "$new" "$deliver"
stage "end"
delivered=1

close_evidence "${dur%.*}"
[ "${KEEP_TAKES:-}" = 1 ] || drop_takes
rm -f "$out/$name".{webm,mp4} "$out/$name-poster.jpg"
ls -la "$deliver"
echo "DELIVERED host=$(hostname) dir=$deliver duration=${dur%.*}s"
if [ -z "$summit" ]; then rm -rf "$evidence"
elif [ "$summit" != collect ]; then "$here/summit-review.sh" "$evidence" || true; fi
