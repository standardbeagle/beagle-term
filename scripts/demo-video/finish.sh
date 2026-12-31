#!/usr/bin/env bash
# Poster still + animated webp (for a README) from an assembled demo.
#   scripts/demo-video/finish.sh close-the-window   # reads close-the-window/out/<name>.webm, writes beside it
#   POSTER_AT=12 scripts/demo-video/finish.sh close-the-window   # take the poster at 12s instead of 6s
set -euo pipefail
dir="$(cd "$(dirname "$0")" && pwd)/${1:?usage: finish.sh <demo-dir>}"
name=$(node -e "console.log(require(process.argv[1]).name)" "$dir/demo.json")
src="$dir/out/$name.webm"
[ -f "$src" ] || { echo "no $src - record it first" >&2; exit 1; }
at="${POSTER_AT:-6}"
ffmpeg -y -v error -ss "$at" -i "$src" -frames:v 1 -vf scale=960:-1 "$dir/out/$name-poster.webp"
# Loops forever like a gif; 8 fps at 720 wide keeps it README-sized.
ffmpeg -y -v error -i "$src" -vf "fps=8,scale=720:-1:flags=lanczos" -loop 0 \
  -c:v libwebp -quality 70 -compression_level 6 "$dir/out/$name-demo.webp"
ls -la "$dir/out/$name"*
