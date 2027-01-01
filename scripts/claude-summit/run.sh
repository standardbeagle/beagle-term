#!/usr/bin/env bash
# Runs the nine tasks on THIS machine (a fleet runner) and leaves the evidence in scripts/claude-summit/out/.
#
#   run.sh --prepare [--agent claude|agy|codex]    build the app, frontend deps and bctl (the panel side needs it)
#   run.sh [--agent claude|agy|codex] [--side panel|terminal] [--tasks 1,2,9]
#
# The app and the agent run in a bubblewrap sandbox that changes names only: the host is `devbox`, the user is
# `demo` and the home is /home/demo, so no picture shows a real machine or person. The agent keeps using this
# machine's own sign-in, in its own place; nothing here reads or copies it.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
agent=claude; case " $* " in *" --agent agy "*) agent=agy;; *" --agent codex "*) agent=codex;; esac
if [ $agent = agy ]; then   # before the build: a machine without the right agy can't take the run
  # agy installs only its newest version. So a round names the one it needs and keeps it, as the machine's own moves on.
  version="${SUMMIT_AGY_VERSION:-1.6.6}"
  program="$HOME/.cache/claude-summit/agy-$version/agy"
  if [ ! -x "$program" ]; then
    mine="$HOME/.local/share/agy/bin/agy"; [ -x "$mine" ] || mine="$(command -v agy)"
    has="$(AGY_CLI_DISABLE_AUTO_UPDATE=1 "$mine" --version)"
    [ "$has" = "$version" ] || { echo "this machine has agy $has, the round needs $version" >&2; exit 1; }
    mkdir -p "${program%/*}"; ln -f "$mine" "$program" 2>/dev/null || cp "$mine" "$program"
  fi
  token=.gemini/antigravity-cli/antigravity-oauth-token
  [ -s "$HOME/$token" ] || { echo "agy is not signed in on this machine" >&2; exit 1; }
fi
if [ $agent = codex ]; then
  program="$HOME/.local/bin/codex-acp"
  [ -x "$program" ] && [ -s "$HOME/.codex/auth.json" ] || { echo "this machine has no signed-in codex-acp" >&2; exit 1; }
fi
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

own=()   # what the agent sees differently in the home folder
if [ $agent = claude ]; then
  # Claude Code: this version for every run, in a place of its own, so a round compares like with like on any runner.
  version="${SUMMIT_CLAUDE_VERSION:-2.1.358}"
  claude_dir="$HOME/.cache/claude-summit/claude-$version"
  program="$claude_dir/node_modules/@anthropic-ai/claude-code-linux-x64/claude"   # the program itself: works where npm skips install scripts
  if [ ! -x "$program" ]; then
    mkdir -p "$claude_dir"
    exec 9>"$claude_dir/.lock"; flock 9
    [ -x "$program" ] || npm install --silent --no-audit --no-fund --prefix "$claude_dir" "@anthropic-ai/claude-code@$version" >&2
    exec 9>&-
  fi
elif [ $agent = codex ]; then
  # A throwaway ~/.codex with this machine's sign-in in its own place: Codex renews it there, as it always does.
  codex="$(mktemp -d)"; : > "$codex/auth.json"
  for h in "$HOME" /home/demo; do own+=(--bind "$codex" "$h/.codex" --bind "$HOME/.codex/auth.json" "$h/.codex/auth.json"); done
else
  # A throwaway ~/.gemini with only this machine's sign-in in it, read-only and in its own place.
  gemini="$(mktemp -d)"; mkdir "$gemini/home" "$gemini/none"
  node -e 'import(process.argv[1]).then((m) => m.configure(process.argv[2]))' "$here/lib/agy.mjs" "$gemini/home"
  : > "$gemini/home/$token"
  for h in "$HOME" /home/demo; do
    own+=(--bind "$gemini/home/.gemini" "$h/.gemini" --ro-bind "$HOME/$token" "$h/$token" --bind "$gemini/none" "$h/.agents")
  done
fi

names="$(mktemp -d)"
trap 'rm -f "$names/passwd"; rmdir "$names"' EXIT
sed "s#^$(id -un):\(.*\):$HOME:#demo:\1:/home/demo:#" /etc/passwd > "$names/passwd"
in_demo() { printf '%s' "${1/#$HOME//home/demo}"; }
# The machine's own installs are read-only in here: an update from inside would point them at /home/demo.
locked=()
for d in .local/bin .local/share/claude .local/share/agy; do
  [ -d "$HOME/$d" ] && locked+=(--ro-bind "$HOME/$d" "$HOME/$d" --ro-bind "$HOME/$d" "/home/demo/$d")
done
status=0
bwrap --dev-bind / / --tmpfs /home --bind "$HOME" "$HOME" --bind "$HOME" /home/demo "${locked[@]}" "${own[@]}" \
  --unshare-user --unshare-uts --hostname devbox --ro-bind "$names/passwd" /etc/passwd --die-with-parent \
  --setenv HOME /home/demo --setenv USER demo --setenv LOGNAME demo \
  --setenv SUMMIT_TTYD "$ttyd" --setenv SUMMIT_ENGINE "$AGNT_ENGINE_DIR" --setenv TZ UTC --setenv "SUMMIT_${agent^^}" "$(in_demo "$program")" \
  --setenv BEAGLE_DEMO_CONTAINER 0 \
  --chdir "$(in_demo "$here")" node run.mjs "$@" || status=$?
exit $status
