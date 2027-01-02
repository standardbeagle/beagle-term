#!/usr/bin/env bash
# The pictures of a finished film, written beside it: <name>-poster.webp, and on request <name>-demo.webp, an animation
# that plays by itself in a README. record.sh runs this; by itself it makes them again for a film already delivered.
#
#   scripts/demo-video/finish.sh close-the-window [folder [picture]]   # the folder with <name>.webm; default out/deliver/<name>
#   POSTER_AT=12 scripts/demo-video/finish.sh close-the-window
#   BEAGLE_DEMO_ANIMATION=1 scripts/demo-video/finish.sh close-the-window
#
# The poster is made from the picture, when one is given: filmcut leaves it with the film, and record.sh hands it over. Without
# one it is taken from the film at POSTER_AT, else at the demo's "poster" key, else at 6 s (lib/run-spec.mjs asks filmcut for
# the same). "animation": true in the demo.json asks for the animation too: only a short film of 15 to 18 s makes one that a
# README can carry (93 s came to 21 MB).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
demo="$here/${1:?usage: finish.sh <demo-dir> [folder [picture]]}/demo.json"
[ -f "$demo" ] || { echo "no $demo" >&2; exit 2; }
key() { node -p 'String(require(process.argv[1])[process.argv[2]] ?? "")' "$demo" "$1"; }
name=$(key name)
film="${2:-${BEAGLE_DEMO_DELIVER:-$here/out/deliver}/$name}/$name"
[ -f "$film.webm" ] || { echo "no $film.webm: record it first" >&2; exit 1; }

picture() {   # picture <file> <ffmpeg arguments>...
  local file=$1; shift
  rm -f "$file"
  # Some versions of ffmpeg call it a success when there was no picture to take, as for a poster after the film's end.
  timeout --kill-after=10s 10m ffmpeg -nostdin -y -v error "$@" "$file" && [ -s "$file" ] ||
    { echo "[finish] $file could not be made (arguments: $*); a poster's time must be within the film" >&2; exit 1; }
}
if [ -n "${3:-}" ]; then picture "$film-poster.webp" -i "$3" -vf scale=960:-1 -frames:v 1
else
  at="${POSTER_AT:-$(key poster)}"
  # The picture on screen at that time. In the film a picture that stays is one long frame, and -ss would give the one after it,
  # up to a second later: so the gaps are filled first, at the films' 30 pictures a second.
  picture "$film-poster.webp" -i "$film.webm" -vf "fps=30,trim=start=${at:-6},scale=960:-1" -frames:v 1
fi
if [ "${BEAGLE_DEMO_ANIMATION:-}" = 1 ] || [ "$(key animation)" = true ]; then
  # Loops like a gif; 8 fps at 720 wide.
  picture "$film-demo.webp" -i "$film.webm" -vf "fps=8,scale=720:-1:flags=lanczos" -loop 0 -c:v libwebp -quality 70 -compression_level 6
fi
