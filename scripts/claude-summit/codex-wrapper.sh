#!/bin/bash
# `codex-acp` for the panel: the real adapter and the Codex it brings. Its folder ~/.codex is a throwaway one with only
# the machine's sign-in in it (run.sh), so none of the user's own rules, settings or MCP servers load.
export HOME=/home/demo
unset XDG_CONFIG_HOME XDG_DATA_HOME XDG_STATE_HOME XDG_CACHE_HOME DBUS_SESSION_BUS_ADDRESS CODEX_HOME
export TZ=UTC
if [ "${1:-}" = --version ]; then
  exec sed -n 's/^  "version": "\(.*\)",$/\1/p' "$HOME/.local/share/acp-adapters/node_modules/@agentclientprotocol/codex-acp/package.json"
fi
echo real > "$SUMMIT_MODE_FILE"
exec "$SUMMIT_CODEX" "$@"
