#!/bin/bash
# `agy` for both sides of the comparison: the real program and one model. Its folder ~/.gemini is a throwaway one with
# only the machine's sign-in in it, read-only (run.sh), so none of the user's own rules, settings or MCP servers load.
# $SUMMIT_MOCK_FILE, when it exists, holds a loopback URL: agy then talks to that mock with a made-up token from a
# throwaway home (task 9), never with the real sign-in.
export HOME=/home/demo
unset XDG_CONFIG_HOME XDG_DATA_HOME XDG_STATE_HOME XDG_CACHE_HOME DBUS_SESSION_BUS_ADDRESS
export AGY_CLI_DISABLE_AUTO_UPDATE=1 AGY_CLI_HIDE_ACCOUNT_INFO=1 TZ=UTC
mode=real
model=(--model "$SUMMIT_MODEL")
if [ -s "$SUMMIT_MOCK_FILE" ]; then
  mode=mock
  CLOUD_CODE_URL="$(cat "$SUMMIT_MOCK_FILE")"
  export CLOUD_CODE_URL HOME="$SUMMIT_MOCK_CONFIG"
  model=()   # it reads the list of models from the server, and refuses a name it has not read
fi
extra=()
# `agy acp` takes no model: it starts with its default, which the chat shows. The shared server would outlive the run.
case "${1:-}" in ''|-*) extra+=(--no-server "${model[@]}") ;; esac
# The driver types nothing until it has read here that this wrapper ran, and in which mode.
echo "$mode" > "$SUMMIT_MODE_FILE"
exec "$SUMMIT_AGY" "${extra[@]}" "$@"
