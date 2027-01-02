#!/usr/bin/env bash
# Is a film whole? record.sh asks before the new film takes the delivered one's place.
#
#   scripts/demo-video/lib/check-film.sh <film without extension>   # <film>.webm, <film>.mp4 and <film>.timing.txt
#
# Prints the film's length in seconds. Ends with an error, and says everything that is wrong, unless both files have picture and
# sound, both last as long as timing.txt says with sound up to the last word at least, and the MP4 is in the limited range and names its matrix, primaries and transfer:
# Chromium shows an HD MP4 that names only its matrix up to 39 of 255 levels off. Which matrix it is does not matter here:
# filmcut's films are BT.601, one that deliver-video.sh converted is BT.709, and a browser shows both as they are labelled.
#
# Env: BEAGLE_DEMO_PROBE_TIMEOUT (default 1m) - the limit of one ffprobe call, which reads a film in about a second
set -euo pipefail
export LC_ALL=C   # a decimal point, whatever the machine speaks
film="${1:?usage: check-film.sh <film without extension>}"
limit="${BEAGLE_DEMO_PROBE_TIMEOUT:-1m}"
wrong=()

seconds=$(sed -nE '1s/^timing report .* ([0-9]+(\.[0-9]+)?)s$/\1/p' "$film.timing.txt")
[ -n "$seconds" ] || { echo "[check-film] $film.timing.txt does not begin with the film's length" >&2; exit 1; }

# Without music or an effect at the end, the sound ends with the last word. The engine says how long before the end that is.
tail=$(sed -nE 's/^ *tail after last word: (-?[0-9]+(\.[0-9]+)?)s$/\1/p' "$film.timing.txt")
last_word=$(awk -v all="$seconds" -v tail="${tail:-0}" 'BEGIN { print all - tail }')

within() { awk -v x="$1" -v from="$2" -v to="$3" -v slack="$4" 'BEGIN { exit !(x >= from - slack && x <= to + slack) }'; }

# What ffprobe knows of a file, as one line: where its picture, its sound and the file end, and the picture's four labels.
# A WebM says no length for its streams, and a file that was cut short still says its full one: so the packets are read.
probe() {   # probe <file>
  timeout --kill-after=10s "$limit" ffprobe -v fatal -of compact -show_entries \
    format=duration:stream=index,codec_type,color_range,color_space,color_primaries,color_transfer:packet=stream_index,pts_time,duration_time "$1" |
    awk -F'|' '
      { split("", v); for (i = 2; i <= NF; i++) { at = index($i, "="); v[substr($i, 1, at - 1)] = substr($i, at + 1) } }
      function named(x) { return x == "" || x == "N/A" || x == "unspecified" || x == "reserved" ? "unknown" : x }
      $1 == "packet" && v["pts_time"] != "N/A" { end = v["pts_time"] + v["duration_time"]; s = v["stream_index"]; if (end > ends[s]) ends[s] = end }
      $1 == "stream" && !(v["codec_type"] in first) { first[v["codec_type"]] = v["index"] }
      $1 == "stream" && v["codec_type"] == "video" && !labels { labels = named(v["color_range"]) " " named(v["color_space"]) " " named(v["color_primaries"]) " " named(v["color_transfer"]) }
      $1 == "format" { file = v["duration"] + 0 }
      function of(type) { return type in first ? ends[first[type]] + 0 : "none" }
      END { print of("video"), of("audio"), file + 0, labels }'
}

ends=()   # where the sound of each file ends
check() {   # check <file> <how much earlier or later its picture may end>
  local file=$1 slack=$2 found code=0 picture sound whole range matrix primaries transfer name
  name=$(basename "$file")
  found=$(probe "$file") || code=$?
  case $code in
    0) ;;
    124 | 137) wrong+=("$name: ffprobe gave no answer within $limit"); return ;;
    *) wrong+=("$name: ffprobe cannot read it"); return ;;
  esac
  read -r picture sound whole range matrix primaries transfer <<<"$found"
  if [ "$picture" = none ]; then wrong+=("$name has no picture")
  elif ! within "$picture" "$seconds" "$seconds" "$slack"; then wrong+=("$name: its picture ends at $picture s, the film at $seconds s"); fi
  if [ "$sound" = none ]; then wrong+=("$name has no sound")
  elif ! within "$sound" "$last_word" "$seconds" 0.5; then wrong+=("$name: its sound ends at $sound s, the last word at $last_word s and the film at $seconds s")
  else ends+=("$sound"); fi
  within "$whole" "$seconds" "$seconds" 0.5 || wrong+=("$name is $whole s long, the film $seconds s")
  [[ $file = *.mp4 && $picture != none ]] || return 0
  [ "$range" = tv ] || wrong+=("$name: its colour range is $range, not tv")
  [ "$matrix" != unknown ] || wrong+=("$name does not name its colour matrix")
  [ "$primaries" != unknown ] || wrong+=("$name does not name its colour primaries")
  [ "$transfer" != unknown ] || wrong+=("$name does not name its colour transfer")
}

# In the WebM a picture that stays is one frame of up to a second, and its packet does not say so.
check "$film.webm" 1.5
check "$film.mp4" 0.5
[ ${#ends[@]} -lt 2 ] || within "${ends[0]}" "${ends[1]}" "${ends[1]}" 0.5 ||
  wrong+=("the sound ends at ${ends[0]} s in the WebM and at ${ends[1]} s in the MP4")
[ ${#wrong[@]} = 0 ] || { printf '[check-film] %s\n' "${wrong[@]}" >&2; exit 1; }
echo "$seconds"
