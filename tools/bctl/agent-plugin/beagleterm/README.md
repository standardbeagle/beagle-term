# beagleterm agent plugin

Teaches coding agents what BeagleTerm can do: seventeen skills (`skills/`) and the `bctl mcp`
server (`.mcp.json`). It is a Claude Code plugin; the skills follow the Agent Skills format, so
Codex, opencode, Gemini CLI and Copilot CLI read them too.

These files are the single source. `bctl` embeds them (`skill print|install`, `plugin
install` and `agents setup` hand them out), and every package ships them beside `bctl` as
`agent-plugin/` for the session server to offer.

## Install

Inside a BeagleTerm terminal there is nothing to do for Claude Code: the session server names this
directory in `CLAUDE_CODE_PLUGIN_DIRS`, which loads it for that session only and writes no config.
Turn that off with `BEAGLE_AGENT_PLUGIN=off`, or `"enabledPlugins": {"beagleterm@inline": false}`.

To install it permanently, on this machine or any WSL/SSH host that has `bctl`:

    bctl plugin install                       # Claude Code, user scope (--scope project|local)
    bctl agents setup --agent codex,opencode  # or all; `bctl agents status` lists them; --scope project
    bctl agents setup --agent all --dry-run   # show what would change, write nothing

Both are idempotent, leave your own entries alone, and save `<file>.beagle-bak-<time>` before
changing a file. From a checkout: `claude plugin marketplace add <repo> && claude plugin install
beagleterm@beagleterm`. From GitHub, in Claude Code:

    /plugin install beagleterm --marketplace standardbeagle/beagle-term

The MCP server needs `bctl` on PATH. Outside BeagleTerm the MCP server starts and the skills load;
a tool call fails when no session server can be reached.

## Evals

`evals/` checks that the skills steer an agent to the window (a question, an interview, a panel, the
browser, an operation) instead of terminal text. The MCP server is mocked, so nothing touches a real
session server; `bctl` does not export the suite.

    claude plugin eval tools/bctl/agent-plugin/beagleterm --runs 3
