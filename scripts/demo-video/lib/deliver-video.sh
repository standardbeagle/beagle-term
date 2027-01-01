#!/usr/bin/env bash
# Write the two files of a film that viewers get, <out>.webm and <out>.mp4, both in the limited colour range.
#
#   scripts/demo-video/lib/deliver-video.sh <film.webm> <out without extension>
#
# The browser's screencast is full range (JPEG), and a cut can come out that way. In BeagleTerm's window on a viewer's
# computer such films flashed their first picture and stopped, while they played on every test machine; the limited-range ones played.
# So a full-range film is converted here, and a file that is not limited range afterwards is an error.
set -euo pipefail
src="${1:?usage: deliver-video.sh <film.webm> <out without extension>}"; out="${2:?usage: deliver-video.sh <film.webm> <out without extension>}"
range() { ffprobe -v error -select_streams v:0 -show_entries stream=color_range -of csv=p=0 "$1"; }

picture=()
if [ "$(range "$src")" = pc ]; then
  # Without the flags every colour comes out 2 to 4 of 255 too dark.
  picture=(-vf "scale=in_color_matrix=bt601:in_range=pc:out_color_matrix=bt709:out_range=tv:flags=accurate_rnd+full_chroma_int+bicubic,format=yuv420p"
    -color_range tv -colorspace bt709 -color_primaries bt709 -color_trc bt709)
  ffmpeg -nostdin -y -v error -i "$src" "${picture[@]}" -c:v libvpx-vp9 -crf 27 -b:v 0 -deadline good -cpu-used 3 -row-mt 1 -c:a copy "$out.webm"
else
  cp "$src" "$out.webm"
  picture=(-pix_fmt yuv420p -color_range tv)
fi
# The same film for browsers that do not play the WebM; faststart puts the index first, so it starts before it is loaded.
ffmpeg -nostdin -y -v error -i "$src" "${picture[@]}" -c:v libx264 -preset slow -crf 20 -c:a aac -b:a 160k -movflags +faststart "$out.mp4"

for file in "$out.webm" "$out.mp4"; do
  [ "$(range "$file")" = tv ] || { echo "[record] $file is not in the limited colour range: some viewers' browsers stop it at its first picture" >&2; exit 1; }
done
