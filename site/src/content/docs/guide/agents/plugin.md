---
title: Agent plugin and MCP server
description: Give Claude Code, Codex, opencode, Gemini CLI, Copilot CLI, and other agents BeagleTerm's 129 MCP tools and 17 skills so agents can read terminals, split panes, open files, and ask structured questions.
head:
  - tag: title
    content: BeagleTerm MCP server and agent plugin for coding agents
---

BeagleTerm's agent plugin lets a coding agent read and type into your terminals, split panes, open files, diffs, and browser panels, and ask structured questions instead of printing raw text. It can also run commands on the **session server**—the program behind your window that owns your terminals and chats—and message other agents.

`bctl mcp` is BeagleTerm's **MCP server** (the program an agent starts to call BeagleTerm's tools over the Model Context Protocol). Built-in **skills** teach the agent which tools to call and when. BeagleTerm ships no AI model and stores no sign-in; you install and sign in to each agent yourself where the session runs.

In BeagleTerm, you type `/claude` or `/acp` to open a chat panel. Claude Code 2.1.280 or later in a terminal or `/claude` chat needs no setup. `/acp` chats (for agents speaking the Agent Client Protocol) get offered the MCP server automatically too. Codex, opencode, Copilot CLI, Qwen Code, goose, and Pi need no setup in a BeagleTerm terminal either, and BeagleTerm asks once before it sets up Gemini CLI, Crush, Factory Droid, or Cursor CLI ([Other agents in a terminal](#other-agents-in-a-terminal)). Older or standalone Claude Code doesn't load the plugin by itself ([Claude Code elsewhere](#claude-code-elsewhere)).

## Inside a BeagleTerm terminal

Every packaged build ships `agent-plugin/beagleterm` beside `bctl`. That covers local desktops (sidebar tabs), WSL (`/wsl`), and SSH workspaces (`/workspace user@host`, Linux x64), where BeagleTerm runs a session server. Plain `/ssh` and `/docker` tabs open only a terminal with no remote session server, so they don't carry the plugin.

When the session server starts a terminal or `/claude` chat, it appends that folder to `CLAUDE_CODE_PLUGIN_DIRS`. Claude Code 2.1.280 or later loads it for that session only, writes no config files, and overrides any installed copy so it doesn't load twice. With the plugin loaded, Claude Code reports whether it's working, ready, or needs you, so you don't need separate hooks here.

Start `claude` and run [Check the connection](#check-the-connection). Older Claude Code versions ignore `CLAUDE_CODE_PLUGIN_DIRS` (see [Claude Code elsewhere](#claude-code-elsewhere)).

### Other agents in a terminal

Start one of these agents in a BeagleTerm terminal and it has BeagleTerm's tools. Where the agent allows it, BeagleTerm passes them along for that start only and writes nothing to your settings.

| Agent | Setup | What it gets |
| --- | --- | --- |
| Codex, opencode, Copilot CLI | None | MCP tools. Run [`bctl agents setup`](#set-up-an-agent-yourself) to add the skills. |
| Qwen Code | None, unless your computer has its own Qwen Code system defaults | MCP tools |
| goose | None with `goose session` or `goose run`; a bare `goose` can't take them | MCP tools |
| Pi | None | Skills that use the `bctl` command. Pi doesn't support MCP. |
| Gemini CLI, Crush, Factory Droid, Cursor CLI | Say yes once | MCP tools and skills |

The last group reads tools only from its own settings file. The first time you run one, a card asks whether BeagleTerm may add them, naming the file and showing the text. Pick **Yes**, **Not now**, or **Never** for that agent. You can only say yes in the window on your computer, not from a phone. After **Not now**, it may ask again in a week.

If your shell profile puts the real `codex` or `copilot` ahead of BeagleTerm's on `PATH`, the agent starts without the tools and you get the same card.

## Built-in `/acp` chats

When you open an `/acp` chat (`/acp copilot`, `/acp opencode`, `/acp agy`, `/acp cursor`, or `/acp codex`), the session server offers BeagleTerm's MCP server automatically. `/acp codex` needs the `codex-acp` adapter (`npm install -g @agentclientprotocol/codex-acp`). Whether the agent uses it is up to the agent.

Because an `/acp` chat doesn't run inside a terminal, tools that need one—such as panels—answer `no-identity`. Notices, questions, messages, `beagleterm_capabilities`, and `terminal_list` still work, so you can run [Check the connection](#check-the-connection) in the chat. The first two switches under [Turn it off](#turn-it-off) disable this offer.

## Set up an agent yourself

Use this for an agent outside BeagleTerm, or to add the skills. The agent looks up `bctl mcp` in its own config file. `bctl agents setup` writes for the user by default (`--scope user`). It adds the entry that starts `bctl mcp` and copies the skills into `~/.agents/skills/<name>/SKILL.md` (or `./.agents/skills/` with `--scope project`).

Before rewriting a non-empty file, `bctl agents setup` saves `<file>.beagle-bak-<timestamp>`. An MCP entry you changed is reported and left alone. A copied `SKILL.md` you edited is backed up and replaced, so run `--dry-run` first to preview changes.

Run `bctl agents setup` without `--agent` to list agent CLIs on `PATH` without writing files. Preview first, then run it:

```bash
bctl agents setup --agent codex --dry-run
bctl agents setup --agent codex
```

Pass a comma-separated list (`codex,opencode`) or `all` for multiple CLIs. `--dry-run` previews what would be written:

```text
$ bctl agents setup --agent codex --dry-run
# dry run: would append to /home/you/.codex/config.toml
[mcp_servers.beagleterm]
command = "bctl"
args = ["mcp"]
env_vars = ["BEAGLE_PROCESS_ID", "BEAGLE_PROCESS_TOKEN", "BEAGLE_DAEMON_SOCKET", "BEAGLETERM_INSTANCE"]

# dry run: would write /home/you/.agents/skills/bctl/SKILL.md
# dry run: would write /home/you/.agents/skills/beagleterm-agent-teams/SKILL.md
...
```

| `--agent` value | User-scope MCP config | Project-scope MCP config |
| --- | --- | --- |
| `codex` | `~/.codex/config.toml` (or `$CODEX_HOME/config.toml`) | `.codex/config.toml` (read once the project is trusted) |
| `opencode` | `~/.config/opencode/opencode.json` (or `$XDG_CONFIG_HOME/opencode/`) | `./opencode.json` (or `opencode.jsonc`) |
| `gemini` | `~/.gemini/settings.json` | `.gemini/settings.json` |
| `copilot` | `~/.copilot/mcp-config.json` (or `$COPILOT_HOME/mcp-config.json`) | `.github/mcp.json` |
| `qwen` | `~/.qwen/settings.json` | `.qwen/settings.json` |
| `crush` | `~/.config/crush/crush.json` (or `$XDG_CONFIG_HOME/crush/`) | `.crush.json` |
| `droid` | `~/.factory/mcp.json` | `.factory/mcp.json` |
| `cursor-agent` | `~/.cursor/mcp.json` | `.cursor/mcp.json` |

`goose` and `pi` get BeagleTerm's tools and skills only in its terminals; there's nothing to write for them.

Running `bctl agents setup` again with the same `--agent` says everything is current. Run `bctl agents status` to see what's registered, then check the connection below.

## Check the connection

In any session—Claude Code in a terminal, a built-in `/acp` chat, or another CLI—ask the agent to call `beagleterm_capabilities`, then `terminal_list`.

When connected, `beagleterm_capabilities` reports the session server as reachable and `terminal_list` lists your open terminals. With no session server running, `beagleterm_capabilities` says it's unreachable and `terminal_list` returns a connection error. `bctl` doesn't start a session server; open BeagleTerm and try again.

If tools are missing in Claude Code, check `claude --version` first; versions below 2.1.280 don't load the plugin by themselves ([Claude Code elsewhere](#claude-code-elsewhere)). Otherwise check that `bctl` is on `PATH` ([bctl on its own](../../install/#bctl-on-its-own)) and, for `bctl agents setup` CLIs, run `bctl agents status`.

## Claude Code elsewhere

Outside BeagleTerm, `CLAUDE_CODE_PLUGIN_DIRS` isn't set. Claude Code older than 2.1.280 doesn't load the plugin by itself. Install it with these marketplace commands in Claude Code, or `bctl plugin install` below:

```text
/plugin marketplace add standardbeagle/beagle-term
/plugin install beagleterm@beagleterm
```

### Offline install with `bctl`

On a local, WSL, or SSH host without network access—or to match your `bctl` binary—install the copy bundled in `bctl` (`bctl agents setup --agent claude` runs the same install). Note that `--scope project` writes this machine's path into `.claude/settings.json`; the command warns you and points to `--scope local` for shared repositories.

```bash
bctl plugin install                 # user scope (default)
bctl plugin install --scope project # project scope (.claude/settings.json)
bctl plugin install --scope local   # local scope (.claude/settings.local.json)
bctl plugin install --dry-run       # preview without writing
```

`bctl plugin install` exports the marketplace to `%LOCALAPPDATA%\BeagleTerm\agent-marketplace` (Windows) or `${XDG_DATA_HOME:-~/.local/share}/beagleterm/agent-marketplace` (Linux, macOS). `BEAGLE_AGENT_PLUGIN_DIR` overrides that path, and `--dir` wins over both. It then runs `claude plugin marketplace add` and `claude plugin install beagleterm@beagleterm`. Without `claude` on `PATH`, it merges `extraKnownMarketplaces` and `enabledPlugins` into `settings.json` with a `.beagle-bak-<timestamp>` backup, leaving existing entries alone.

Use `bctl plugin path`, `bctl plugin list`, or `bctl plugin export` to inspect or extract the plugin without registering it. Open BeagleTerm and run [Check the connection](#check-the-connection).

## Any MCP client

`bctl mcp` speaks MCP over stdio, so any stdio MCP client can register it. Doing so gives the tools without the skills:

```bash
claude mcp add beagleterm -- bctl mcp
```

For clients that read `.mcp.json`, add this entry and run [Check the connection](#check-the-connection):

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

## MCP tool groups

`bctl mcp` exposes 129 tools. Here are the main groups an agent calls:

| Group | Tools |
| --- | --- |
| Terminals | `terminal_*` |
| Desktops (sidebar tabs) | `desktop_*` |
| Operations, templates, checks, and events | `run_command`, `operation_*`, `templates_list`, `checks_get`, `check_report`, `events_*` |
| Notices and structured interviews | `notice_*`, `interview_*` |
| Surfaces, pinned notes, and widgets | `surface_*`, `note_pin`, `widget_*` |
| Window UI, menu actions, HTTP, and PowerShell | `ui`, `gui_status`, `action_*`, `http_request`, `powershell_*` |
| Messaging across hosts | `process_list`, `message_*` |
| Unmerged branches and interactive rebase | `branch_*`, `history_*` |
| Host services (long-running programs) | `service_*` |
| Account outlook (remaining AI limits) | `account_outlook` |
| Projects, backlog, and fleet (all beta) | `project_*`, `backlog_*`, `fleet_*`, `provenance_of` |
| Secrets (names only) | `secret_list` |
| Activity, shutdown, and capabilities | `activity_report`, `shutdown_*`, `beagleterm_capabilities` |

Most session-server tools accept an optional `host` (`wsl://...` or `ssh://...`), with `BEAGLE_HOST` setting the default. See [MCP tools](../../reference/mcp-tools/) for the full list—including `status_*`, `shells_list`, `container_*`, `serve_*`, `leftover_*`, `machine_outlook`, and `user_formats`—and the exceptions to `host`.

## The 17 skills

Each skill teaches an agent to use part of BeagleTerm instead of printing raw text. See [Agents in BeagleTerm](../../features/agents-in-beagleterm/) for what these show in the window.

| Skill | What the agent can do for you |
| --- | --- |
| `bctl` | Pick the right window panel for a task, and run basic terminal and session-server commands. |
| `beagleterm-actions` | Add commands to folder, project (beta), worktree, and host menus or the palette; run them and show a notification or terminal. |
| `beagleterm-agent-teams` | Open agent-team panes as tiles and windows as desktops via built-in `tmux` support (`TMUX`, `TMUX_PANE`). |
| `beagleterm-backlog` | Queue `claude` or `agy` sessions in a project's backlog (projects and backlogs are beta) and import tracker tasks. |
| `beagleterm-browser` | Open web pages or sign-in flows with automatic port forwarding, and watch console and network events. |
| `beagleterm-catch-up` | Clean up an old branch, PR, or worktree, drop superseded work, rebase what's left, and ask the next step in one question. |
| `beagleterm-desktops` | Create, rename, detach, reattach, and shut down desktops, move terminals between them, park one in the right-hand dock, and focus either. |
| `beagleterm-fleet` | Lease shared machines in a fleet (beta), reserve capacity, check background runs, and look up where a run came from. |
| `beagleterm-interview` | Walk you through several decisions with interactive cards (choices, mockups, sliders, rankings, sketches) and a summary. |
| `beagleterm-messaging` | Send and read mailbox messages across local, WSL, and SSH hosts without typing into prompts ([Process messaging](../../../docs/features/process-messaging/)). |
| `beagleterm-notices` | Post status updates, reports, and single-decision cards to the queue and [Inbox](../../inbox/) (beta). |
| `beagleterm-operations` | Run session-server commands, read `file:line` checks, update dock status, and wait on events. |
| `beagleterm-secrets` | Run commands with credentials from **Settings > Secrets** without reading or printing their values. |
| `beagleterm-surfaces` | Show and update tables, charts, progress panels, pinned notes, plans, forms, and HTML pages. |
| `beagleterm-terminals` | List, read, watch, type into, wait on, rename, split, and stop terminals, or stream read-only output. |
| `beagleterm-widgets` | Read structured data from PowerShell output, rendered widgets, and the HTTP panel, or open problem reports. |
| `beagleterm-window` | Open files, diffs, viewers, git panels, and chat overlays, control the dock, or take a window screenshot. |

## When another client holds a terminal

The window or agent currently typing into a terminal holds it. The session server protects held terminals and operations so another agent can't type over or interrupt active work. Terminals the agent started itself need no override.

On a held target, `terminal_send`, `terminal_key`, `terminal_kill`, `operation_cancel`, and `message_send` (`typed` mode) return a tool error naming the holder and telling the agent to ask you first. When another agent holds it, the error gives its client ID; once you agree, the agent retries with `force="<clientId>"`. When your window holds it, retrying with `force="user"` opens an Allow/Deny prompt, and nothing goes in without approval. If the holder changes before that retry, the server refuses again and names the new holder without suggesting another override.

## Turn it off

To stop automatic loading in BeagleTerm terminals and `/acp` chats:

- Turn it off for each agent in **Settings > Add-ons**. This also removes what BeagleTerm added to that agent's own settings.
- Set `BEAGLE_AGENT_PLUGIN=off` on the session server or one session so new terminals give no agent the tools and new `/acp` chats aren't offered the MCP server.
- For Claude Code only, add `"enabledPlugins": {"beagleterm@inline": false}` to its settings.

If a session explicitly sets or unsets `CLAUDE_CODE_PLUGIN_DIRS`, the session server leaves it alone. See [Environment variables](../../reference/environment/).

To remove what `bctl agents setup` added, run `bctl agents remove`:

```bash
bctl agents remove --agent codex
```

There's no `bctl plugin uninstall`. Use `bctl agents remove --agent claude` for a user-scope install, or run this in the project folder for project or local scope:

```bash
claude plugin uninstall beagleterm@beagleterm --scope project   # or local
```
