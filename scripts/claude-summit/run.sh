#!/usr/bin/env bash
# Runs the nine tasks on THIS machine (a fleet runner) and leaves the evidence in scripts/claude-summit/out/.
#
#   run.sh --prepare                         build the app, frontend deps and bctl
#   run.sh [--side panel|terminal] [--tasks 1,2,9]
#
# The app and Claude Code run in a bubblewrap sandbox that changes names only: the host is `devbox`, the user is
# `demo` and the home is /home/demo, so no picture shows a real machine or person. Claude Code keeps using this
# machine's own sign-in, in its own place; nothing here reads or copies it.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
if [ "${1:-}" = --prepare ]; then
  BEAGLE_DEMO_CONTAINER=0 exec node "$repo/scripts/demo-video/start-demo-stack.mjs" --prepare
fi
AGNT_ENGINE_DIR="$("$repo/scripts/demo-video/fetch-engine.sh")"

# ttyd shows the yardstick terminal in the same recording browser. Pinned; fetched only where it is missing.
sha=8a217c968aba172e0dbf3f34447218dc015bc4d5e59bf51db2f2cd12b7be4f55
ttyd="$(command -v ttyd || true)"
if [ -z "$ttyd" ]; then
  ttyd="$HOME/.cache/claude-summit/ttyd"
  if [ ! -x "$ttyd" ]; then
    mkdir -p "$(dirname "$ttyd")"
    curl -fsSL -o "$ttyd.new" https://github.com/tsl0922/ttyd/releases/download/1.7.7/ttyd.x86_64
    echo "$sha  $ttyd.new" | sha256sum -c - >&2
    chmod +x "$ttyd.new" && mv "$ttyd.new" "$ttyd"
  fi
fi

names="$(mktemp -d)"
trap 'rm -f "$names/passwd"; rmdir "$names"' EXIT
sed "s#^$(id -un):\(.*\):$HOME:#demo:\1:/home/demo:#" /etc/passwd > "$names/passwd"
in_demo() { printf '%s' "${1/#$HOME//home/demo}"; }
status=0
bwrap --dev-bind / / --tmpfs /home --bind "$HOME" "$HOME" --bind "$HOME" /home/demo \
  --unshare-user --unshare-uts --hostname devbox --ro-bind "$names/passwd" /etc/passwd --die-with-parent \
  --setenv HOME /home/demo --setenv USER demo --setenv LOGNAME demo \
  --setenv SUMMIT_TTYD "$ttyd" --setenv SUMMIT_ENGINE "$AGNT_ENGINE_DIR" --setenv SUMMIT_CLAUDE "$(command -v claude)" \
  --setenv BEAGLE_DEMO_CONTAINER 0 \
  --chdir "$(in_demo "$here")" node run.mjs "$@" || status=$?
exit $status
