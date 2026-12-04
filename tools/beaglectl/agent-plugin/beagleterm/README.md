# beagleterm agent plugin

Teaches coding agents what BeagleTerm can do: fourteen skills (`skills/`) and the `beaglectl mcp`
server (`.mcp.json`). It is a Claude Code plugin; the skills follow the Agent Skills format, so
Codex, opencode, Gemini CLI and Copilot CLI read them too.

These files are the single source. `beaglectl` embeds them (`skill print|install`, `plugin
install` and `agents setup` hand them out), and every package ships them beside `beaglectl` as
`agent-plugin/` for the session server to offer.

## Install

Inside a BeagleTerm terminal there is nothing to do for Claude Code: the session server names this
directory in `CLAUDE_CODE_PLUGIN_DIRS`, which loads it for that session only and writes no config.
Turn that off with `BEAGLE_AGENT_PLUGIN=off`, or `"enabledPlugins": {"beagleterm@inline": false}`.

To install it permanently, on this machine or any WSL/SSH host that has `beaglectl`:

    beaglectl plugin install                       # Claude Code, user scope (--scope project|local)
    beaglectl agents setup --agent codex,opencode  # or claude, gemini, copilot, all; --scope project
    beaglectl agents setup --agent all --dry-run   # show what would change, write nothing

Both are idempotent, leave your own entries alone, and save `<file>.beagle-bak-<time>` before
changing a file. From a checkout: `claude plugin marketplace add <repo> && claude plugin install
beagleterm@beagleterm`. With GitHub access to the (private) repository, in Claude Code:

    /plugin install beagleterm --marketplace standardbeagle/beagle-term

The MCP server needs `beaglectl` on PATH. Outside BeagleTerm it fails to connect and the skills
still load.
