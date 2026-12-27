#!/bin/bash
# `claude` for both sides of the comparison: the real program, the cheapest model, and none of the user's own
# settings, plugins or MCP servers. $SUMMIT_MOCK_FILE, when it exists, holds a loopback URL: Claude Code then talks
# to that mock with a made-up token and a throwaway config (task 9), never with the real sign-in.
export HOME=/home/demo
unset XDG_CONFIG_HOME XDG_DATA_HOME XDG_STATE_HOME XDG_CACHE_HOME
export DISABLE_AUTOUPDATER=1 CLAUDE_CODE_HIDE_ACCOUNT_INFO=1 IS_DEMO=1 TZ=UTC
# Without this, task 6 passes without picking up any session: the notes Claude keeps by itself answer the question.
export CLAUDE_CODE_DISABLE_AUTO_MEMORY=1
mode=real
if [ -s "$SUMMIT_MOCK_FILE" ]; then
  mode=mock
  ANTHROPIC_BASE_URL="$(cat "$SUMMIT_MOCK_FILE")"
  export ANTHROPIC_BASE_URL CLAUDE_CODE_OAUTH_TOKEN=not-a-real-token CLAUDE_CONFIG_DIR="$SUMMIT_MOCK_CONFIG" CLAUDE_CODE_MAX_RETRIES=1
fi
extra=()
case "${1:-}" in
  ''|-*)
    case " $* " in *' --model '*) ;; *) extra+=(--model "$SUMMIT_MODEL");; esac
    extra+=(--setting-sources project,local --strict-mcp-config) ;;
esac
# Typed in the terminal without arguments: ask before edits, like the panel's own "Ask". Its default is auto mode.
[ $# -eq 0 ] && extra+=(--permission-mode manual)
# The driver types nothing until it has read here that this wrapper ran, and in which mode.
echo "$mode" > "$SUMMIT_MODE_FILE"
exec "$SUMMIT_CLAUDE" "${extra[@]}" "$@"
