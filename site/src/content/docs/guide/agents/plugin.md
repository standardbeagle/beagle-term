---
title: Agent plugin and MCP server
description: Give Claude Code, Codex, opencode, Gemini CLI or Copilot CLI the BeagleTerm MCP server and skills, so agents read terminals, split panes and ask you questions.
head:
  - tag: title
    content: BeagleTerm MCP server and agent plugin for coding agents
---

The `beagleterm` agent plugin gives a coding agent the BeagleTerm MCP server (`bctl mcp`) and 17 skills, so it can read terminals, split panes, post questions to your Inbox, open files and browsers, and run background operations. Inside a BeagleTerm terminal, Claude Code loads it without writing any config file. For Codex, opencode, Gemini CLI or Copilot CLI, run [the setup command below](#codex-opencode-gemini-cli-and-copilot-cli).

## Inside a BeagleTerm terminal

You do not need to install the agent plugin for Claude Code inside a BeagleTerm terminal. Every packaged build ships `agent-plugin/beagleterm` beside `bctl` locally and on every WSL or SSH host the session server deploys to.

When the session server starts a terminal, it appends that directory to `CLAUDE_CODE_PLUGIN_DIRS`. Claude Code (2.1.280 or later) loads it for that session only, writes no config, and replaces any installed copy of the same name so nothing loads twice. Other agent CLIs have no equivalent environment variable; use `bctl agents setup` below.

## Claude Code elsewhere

To use the plugin from a Claude Code session outside a BeagleTerm terminal, add the `standardbeagle/beagle-term` repository as a marketplace, then install the plugin. Run both commands inside Claude Code:

```text
/plugin marketplace add standardbeagle/beagle-term
/plugin install beagleterm@beagleterm
```

## Offline install with `bctl`

`bctl` embeds the full plugin, so you can install the exact copy matching your `bctl` binary on any local, WSL, or SSH host with no network access:

```bash
bctl plugin install                 # user scope (default)
bctl plugin install --scope project # project scope (.claude/settings.json)
bctl plugin install --scope local   # local scope (.claude/settings.local.json)
bctl plugin install --dry-run       # preview without writing
```

`bctl plugin install` exports the embedded marketplace to `%LOCALAPPDATA%\BeagleTerm\agent-marketplace` (Windows) or `$XDG_DATA_HOME/beagleterm/agent-marketplace` (default `~/.local/share/beagleterm/agent-marketplace` on Linux and macOS; override with `--dir` or `BEAGLE_AGENT_PLUGIN_DIR`), then runs `claude plugin marketplace add` and `claude plugin install beagleterm@beagleterm`. Without `claude` on `PATH`, it merges `extraKnownMarketplaces` and `enabledPlugins` into Claude Code's `settings.json` instead.

Other `plugin` subcommands inspect or export without registering: `bctl plugin path`, `bctl plugin list`, and `bctl plugin export`.

## Codex, opencode, Gemini CLI, and Copilot CLI

`bctl agents setup` registers `bctl mcp` in each CLI's config file. When you name any agent other than `claude`, it also copies all 17 skills into `~/.agents/skills/<name>/SKILL.md` (or `./.agents/skills/` with `--scope project`), which Codex, opencode, Gemini CLI, and Copilot CLI all read.

```bash
bctl agents setup --agent codex
bctl agents setup --agent codex,opencode,gemini,copilot
bctl agents setup --agent all --dry-run
```

| `--agent` value | User-scope MCP config | Project-scope MCP config |
| --- | --- | --- |
| `claude` | Claude Code plugin (user scope) | `.claude/settings.json` (`--scope local` uses `settings.local.json`) |
| `codex` | `~/.codex/config.toml` (or `$CODEX_HOME/config.toml`) | `.codex/config.toml` (read once the project is trusted) |
| `opencode` | `~/.config/opencode/opencode.json` (or `$XDG_CONFIG_HOME/opencode/`) | `./opencode.json` (or `opencode.jsonc`) |
| `gemini` | `~/.gemini/settings.json` | `.gemini/settings.json` |
| `copilot` | `~/.copilot/mcp-config.json` (or `$COPILOT_HOME/mcp-config.json`) | `.github/mcp.json` |

Both `plugin install` and `agents setup` are idempotent, leave existing entries you set differently untouched, and save `<file>.beagle-bak-<timestamp>` before modifying any non-empty file. Running `bctl agents setup` without `--agent` prints which agent CLIs are on your `PATH` and writes nothing.

Preview changes first with `--dry-run`:

```text
$ bctl agents setup --agent codex --dry-run
# dry run: would append to /home/you/.codex/config.toml
[mcp_servers.beagleterm]
command = "bctl"
args = ["mcp"]

# dry run: would write /home/you/.agents/skills/bctl/SKILL.md
# dry run: would write /home/you/.agents/skills/beagleterm-agent-teams/SKILL.md
...
```

## Any MCP client

`bctl mcp` speaks the Model Context Protocol over standard input and output. Register it directly in any MCP client that supports stdio servers:

```bash
claude mcp add beagleterm -- bctl mcp
```

For clients that read a `.mcp.json` file, add this entry:

```json
{
  "mcpServers": {
    "beagleterm": {
      "command": "bctl",
      "args": ["mcp"]
    }
  }
}
```

The server exposes its tools in these groups:

| Group | Tools |
| --- | --- |
| Terminals | `terminal_*` |
| Status | `status_*` |
| Actions | `action_*` |
| Serve | `serve_*` |
| Shells | `shells_list` |
| Leftovers | `leftover_*` |
| Containers | `container_*` |
| Machine outlook | `machine_outlook` |
| Projects | `project_*` |
| User formats | `user_formats` |
| Operations, templates, and checks | `run_command`, `operation_*`, `templates_list`, `checks_get`, `check_report` |
| Notices and interviews | `notice_*`, `interview_*` |
| Surfaces and widgets | `surface_*`, `note_pin`, `widget_*` |
| Desktops | `desktop_*` |
| Messaging across hosts | `process_list`, `message_*` |
| Events | `events_*` |
| Backlog | `backlog_*` |
| Fleet and provenance | `fleet_*`, `provenance_of` |
| Secrets | `secret_list` |
| Activity, shutdown, and capabilities | `activity_report`, `shutdown_*`, `beagleterm_capabilities` |
| Window, HTTP, and PowerShell | `ui`, `gui_status`, `http_request`, `powershell_*` |

Most session-server tools accept an optional `host` (`wsl://...` or `ssh://...`); `BEAGLE_HOST` sets the default. [MCP tools](../../reference/mcp-tools/) lists every tool and the exceptions to `host`.

To check the connection, ask the agent to call `beagleterm_capabilities`, then `terminal_list`. MCP calls require a reachable BeagleTerm session server and `bctl` on `PATH`. See [bctl on its own](../../install/#bctl-on-its-own) and [Background tasks and the dock](../../features/background-and-dock/).

## The 17 skills

Each skill teaches an agent to use one part of BeagleTerm instead of printing text into the terminal. See [Agents in BeagleTerm](../../features/agents-in-beagleterm/) for what these show you.

| Skill | What it teaches the agent |
| --- | --- |
| `bctl` | Map from situation to window surface, plus basic terminal and operation commands. |
| `beagleterm-actions` | Add commands to the window's folder, project, worktree and host menus and the palette, run on the host when chosen, and report a toast or open a terminal. |
| `beagleterm-agent-teams` | Built-in `tmux` support (`TMUX`, `TMUX_PANE`) opening panes as tiles and windows as desktops. |
| `beagleterm-backlog` | Queue agent sessions (`claude` or `agy`) per project and import tracker tasks. |
| `beagleterm-catch-up` | Get back into an old branch, PR or worktree in fifteen seconds, or clear it out: drop what is superseded, rebase what is still needed, and ask the next step as one question. |
| `beagleterm-browser` | Open pages or sign-in flows with automatic port forwarding, and watch console/network events. |
| `beagleterm-desktops` | Create, rename, close, reopen, and shut down desktops, move terminals between them, dock a terminal, and bring a desktop or terminal forward. |
| `beagleterm-fleet` | Lease shared machines, reserve capacity, inspect `tman` runs, and query run provenance. |
| `beagleterm-interview` | Ask several decisions as interactive cards (choices, mockups, sliders, rankings, sketches) with a summary. |
| `beagleterm-messaging` | Send and read mailbox messages across local, WSL, and SSH hosts without typing into prompts ([Process messaging](../../../docs/features/process-messaging/)). |
| `beagleterm-notices` | Post status updates, reports, and single-decision option cards to the queue and [Inbox](../../inbox/). |
| `beagleterm-operations` | Run session-server operations, read `file:line` checks, report dock status, and wait on events. |
| `beagleterm-secrets` | Run commands with credentials from **Settings > Secrets** without reading or printing values. |
| `beagleterm-surfaces` | Post and update tables, charts, progress panels, pinned notes, plans, forms, and HTML pages. |
| `beagleterm-terminals` | List, read, watch, type into, wait on, rename, split, and kill terminals, and open a read-only terminal fed from a stream. |
| `beagleterm-widgets` | Query JSON objects from PowerShell, rendered widgets, and the HTTP panel, or open problem reports. |
| `beagleterm-window` | Open files, diffs, viewers, git panels, chat overlays, dock controls, and window screenshots. |

## When another client holds a terminal

The session server protects terminals and operations that another client holds. If an agent calls `terminal_send`, `terminal_key`, `terminal_kill`, `operation_cancel`, or `message_send` in `typed` mode on a held target, the call is refused with a tool error that names the holder:

- **Held by another agent:** the error names the holder's client ID. The agent is instructed to tell you first; if you agree, it repeats the call with `force="<clientId>"`.
- **Held by your desktop window:** the error states that the user's window holds the terminal. After you agree, repeating the call with `force="user"` opens an Allow/Deny consent question in the window so you can approve or deny it directly.

If a terminal changes hands after a forced retry, the server refuses again without suggesting another override.

## Turn it off

To turn off the plugin that BeagleTerm terminals load:

- Set `BEAGLE_AGENT_PLUGIN=off` in the session server's environment or on a session. New terminals then get no `CLAUDE_CODE_PLUGIN_DIRS` entry.
- Or disable it in Claude Code's settings with `"enabledPlugins": {"beagleterm@inline": false}`. BeagleTerm still names the directory, and Claude Code skips it.

If a session explicitly sets or unsets `CLAUDE_CODE_PLUGIN_DIRS`, the session server leaves that variable untouched. See [Environment variables](../../reference/environment/).
