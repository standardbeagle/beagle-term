#!/usr/bin/env bash
# Write the two files of a film that viewers get, <out>.webm and <out>.mp4, both in the limited colour range.
#
#   scripts/demo-video/lib/deliver-video.sh <film.webm> <out without extension>
#
# The MP4 is the one that filmcut left beside the film, <film>.mp4; without one (the ffmpeg renderer makes none) it is made here.
#
# The browser's screencast is full range (JPEG), and a cut can come out that way. In BeagleTerm's window on a viewer's
# computer such films flashed their first picture and stopped, while they played on every test machine; the limited-range ones played.
# So a full-range film is converted here, and a file that does not say it is limited range is refused, before the next encode.
set -euo pipefail
src="${1:?usage: deliver-video.sh <film.webm> <out without extension>}"; out="${2:?usage: deliver-video.sh <film.webm> <out without extension>}"
label() {   # label <color_range or color_space> <file>
  timeout --kill-after=10s 1m ffprobe -v error -select_streams v:0 -show_entries "stream=$1" -of csv=p=0 "$2" ||
    { echo "[record] ffprobe could not read $2, or took longer than a minute" >&2; return 1; }
}
limited() {   # limited <file> [its range, when it is known]
  local is=${2:-}; [ -n "$is" ] || is=$(label color_range "$1")
  [ "$is" = tv ] || { echo "[record] $1 is not in the limited colour range (tv) but \"${is:-none}\": some viewers' browsers stop it at its first picture" >&2; exit 1; }
}
# A film of 93 s takes one to two minutes; past this it hangs.
encode() { timeout --kill-after=10s 15m ffmpeg -nostdin -y -v error "$@"; }

range=$(label color_range "$src")
if [ "$range" = pc ]; then
  # Without the flags every colour comes out 2 to 4 of 255 too dark.
  picture=(-vf "scale=in_color_matrix=bt601:in_range=pc:out_color_matrix=bt709:out_range=tv:flags=accurate_rnd+full_chroma_int+bicubic,setparams=range=tv:colorspace=bt709:color_primaries=bt709:color_trc=bt709,format=yuv420p")
  encode -i "$src" "${picture[@]}" -c:v libvpx-vp9 -crf 27 -b:v 0 -deadline good -cpu-used 3 -row-mt 1 -c:a copy "$out.webm"
  limited "$out.webm"
else
  limited "$src" "$range"
  cp "$src" "$out.webm"
fi
made="${src%.webm}.mp4"
if [ -f "$made" ]; then
  limited "$made"
  cp "$made" "$out.mp4"
  exit 0
fi
if [ "$range" != pc ]; then
  # The film's own matrix, so no colour is converted; the ffmpeg renderer makes BT.601 from sRGB pictures, as filmcut does.
  # All four labels: from the matrix alone Chromium shows an HD MP4 up to 39 of 255 levels off.
  matrix=$(label color_space "$src")
  case $matrix in "" | unknown) matrix=bt470bg ;; esac
  picture=(-vf "setparams=range=tv:colorspace=$matrix:color_primaries=bt709:color_trc=iec61966-2-1,format=yuv420p")
fi
# The same film for browsers that do not play the WebM; faststart puts the index first, so it starts before it is loaded.
# medium: slow took a third more processor time for a film no smaller and no better to look at.
encode -i "$src" "${picture[@]}" -c:v libx264 -preset medium -crf 20 -c:a aac -b:a 160k -movflags +faststart "$out.mp4"
limited "$out.mp4"
