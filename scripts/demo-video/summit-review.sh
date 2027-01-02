#!/usr/bin/env bash
# Have the summit panel score how a film was made, from the evidence of one recording.
#
#   scripts/demo-video/summit-review.sh <evidence dir> [fleet] [filmcut]   # both without a name
#
# record.sh and fleet.sh run it after a recording when BEAGLE_DEMO_SUMMIT=1. The evidence is what lib/evidence.py
# gathered; the rubric is docs/content/summit-rubric-optimization.md. Results go to <evidence dir>/<subject>/: one .raw
# file per judge, and scores.md with the scores, problems and improvements. Nothing is filed by itself: check what the
# judges say against the code, then put what holds in the backlog.
#
# It never fails its caller: without a panel, a judge or filmcut's source it says so and ends with 0.
#
# Env: BEAGLE_DEMO_PANEL (default ~/.claude/skills/summit) - the folder with summit.sh and agg.py
#      JUDGES (default "astra fable glm", the judges the rubric has weights for)
#      BEAGLE_DEMO_COMPARE - the evidence dir of the same film made the other way (ffmpeg, filmcut): filmcut's judges get both
#      FILMCUT_SRC - agnt's site/screenshots folder; default: fetched from github.com/standardbeagle/agnt at FILMCUT_REF (main)
set -uo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
evidence="$(realpath -m "${1:?usage: summit-review.sh <evidence dir> [fleet] [filmcut]}")"; shift
panel="${BEAGLE_DEMO_PANEL:-$HOME/.claude/skills/summit}"
rubric="$here/../../docs/content/summit-rubric-optimization.md"
export JUDGES="${JUDGES:-astra fable glm}"
skip() { echo "[summit] $1" >&2; }

[ -s "$evidence/stages.tsv" ] || { skip "no evidence in $evidence: nothing to review"; exit 0; }
python3 "$here/lib/evidence.py" report "$evidence" > "$evidence/evidence.md" || { skip "the evidence could not be read"; exit 0; }
echo "[summit] evidence: $evidence/evidence.md" >&2
[ -f "$panel/summit.sh" ] && [ -f "$panel/agg.py" ] || { skip "no panel in $panel: review skipped"; exit 0; }

tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT

filmcut_source() {   # prints agnt's site/screenshots folder
  if [ -n "${FILMCUT_SRC:-}" ]; then echo "$FILMCUT_SRC"; return; fi
  local repo="$tmp/agnt"
  { timeout 120 git clone -q --depth 1 --branch "${FILMCUT_REF:-main}" --filter=blob:none --no-checkout https://github.com/standardbeagle/agnt.git "$repo" &&
    git -C "$repo" sparse-checkout set --no-cone /site/screenshots/filmcut/ /site/screenshots/engine/lib/ &&
    timeout 120 git -C "$repo" checkout -q; } >&2 || return 1
  echo "$repo/site/screenshots"
}

review() {   # review <subject> <file>...
  local subject=$1 out="$evidence/$1"; shift
  echo "You judge: $subject." > "$tmp/subject.md"
  rm -rf "$out"; mkdir -p "$out"
  bash "$panel/summit.sh" "$rubric" "$out" "$tmp/subject.md" "$evidence/evidence.md" "$@" >&2 || skip "$subject: the panel stopped early"
  if ! grep -qs '"overall"' "$out"/*.raw; then skip "$subject: no judge answered (see $out/*.raw)"; return; fi
  python3 "$panel/agg.py" -v "$out" > "$out/scores.md" && echo "[summit] $subject: $out/scores.md" >&2 || skip "$subject: the votes could not be added up"
}

other=()
if [ -n "${BEAGLE_DEMO_COMPARE:-}" ]; then
  python3 "$here/lib/evidence.py" report "$BEAGLE_DEMO_COMPARE" > "$tmp/evidence-other-renderer.md" && other=("$tmp/evidence-other-renderer.md")
fi
[ $# -gt 0 ] || set -- fleet filmcut
for subject in "$@"; do
  case $subject in
    fleet) review fleet "$here"/{fleet.sh,record.sh,finish.sh,fetch-engine.sh,start-demo-stack.mjs,house.json} "$here"/lib/{port.sh,deliver-video.sh,check-film.sh,evidence.py} ;;
    filmcut)
      if src=$(filmcut_source) && [ -d "$src/filmcut/src" ]; then
        review filmcut "$src"/filmcut/{README.md,Cargo.toml,build.rs} "$src"/filmcut/src/* "$src/engine/lib/filmcut.mjs" "${other[@]}" \
          "$here"/{record.sh,fetch-engine.sh} "$here/lib/deliver-video.sh"
      else skip "filmcut: no source, review skipped"; fi ;;
    *) skip "no subject $subject (fleet, filmcut)" ;;
  esac
done
exit 0
