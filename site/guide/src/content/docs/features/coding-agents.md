---
title: Coding agents
description: Claude Code and ACP agents (GitHub Copilot CLI, Antigravity, opencode, Codex, Cursor) run as chats owned by the session server.
---

After this page you can start each kind of agent chat, and you know what survives a reload.

## Start a chat

| Command | Agent |
| --- | --- |
| `/claude [prompt]` | Claude Code CLI, driven over its streaming JSON protocol. |
| `/acp [agent]` | An Agent Client Protocol agent. Bare `/acp` runs opencode (or `BEAGLE_ACP_COMMAND` when set). |

`/acp` knows five agents by name and adds the flags that put each into ACP mode:

| Agent | Runs |
| --- | --- |
| `/acp copilot` | GitHub Copilot CLI: `copilot --acp --stdio` |
| `/acp agy` | Google Antigravity CLI: `agy acp` |
| `/acp opencode` | opencode: `opencode acp` (the default) |
| `/acp codex` | Codex, through the official adapter: `codex-acp` |
| `/acp cursor` | Cursor CLI: `agent acp` |

Anything else after `/acp` runs as written, so any ACP agent works: `/acp my-agent`, or `/acp my-agent --serve` with its own flags. Gemini CLI is end-of-life (Antigravity replaced it); use `/acp agy`.

The agent CLI must be installed on the machine that runs the session. In a remote tab, `/claude` and `/acp` run the CLI on that host. If a named agent is missing there, the chat says how to install it and sign in (for Copilot CLI: `npm install -g @github/copilot`, or `winget install GitHub.Copilot` / `brew install --cask copilot-cli`, then run `copilot` and `/login`). The daemon's `PATH` is not your interactive `PATH`, so a CLI installed only through `~/.bashrc` may not be found.

Both share one chat window with permission prompts, and the same activity ring and attention behaviour as terminals.

## What the daemon owns

The chat runs in the session server, not in the window. A reload or disconnect detaches it; the agent keeps running and its output is buffered and replayed on reattach. After a daemon restart the chat reopens read-only with its transcript and a Resume button. See [Persistence](../../features/persistence/).

A permission prompt on a docked terminal shows as `needs-input` in the dock, so you can answer it from another desktop.

## Hooks for other agent CLIs

A bare agent CLI started at a shell prompt is recognised too: the daemon looks for `claude`, `codex`, `gemini`, `opencode`, `copilot`, `kimi`, `goose`, `aider`, `amp`, `crush`, `cursor-agent` or `qwen` among the shell's child processes (by program name, also when a Node or Python launcher hosts it). A recognised agent shows working or idle from how recently it wrote; Claude, Codex and Gemini also show needs-input when an approval prompt is on screen. An agent that reports itself (hooks, OSC 7501) takes precedence. Detection reads the process list on Windows and Linux hosts; on macOS hosts it falls back to self-reports.

`beaglectl hooks print claude`, `codex`, or `gemini` prints a hook configuration that reports working, needs-input, and idle to the dock. `beaglectl hooks install claude`, `codex`, or `gemini` merges it into that CLI's settings, keeps what is already there, and saves a backup first; add `--dry-run` to preview. `beaglectl activity report --state <state>` sets a state by hand.

## Scripting the app

The app exposes a local JSON-RPC control socket (`BEAGLE_CONTROL_SOCKET`, with `BEAGLE_CONTROL_KEY`) that `beaglectl exec`, `beaglectl list`, and `beaglectl status` use.

## The agent plugin

The `beagleterm` plugin gives a coding agent the skills and the MCP server (`beaglectl mcp`) it needs to drive BeagleTerm: list and read terminals, split panes, message other agents, post notices and questions to you, and run long operations.

- **Inside a BeagleTerm terminal** there is nothing to install. The session server names the plugin in each terminal's `CLAUDE_CODE_PLUGIN_DIRS`, so Claude Code loads it for that session only and writes no config. `BEAGLE_AGENT_PLUGIN=off` turns that off.
- **In Claude Code anywhere else**, add this repository as a marketplace and install the plugin:

  ```
  /plugin marketplace add standardbeagle/beagle-term
  /plugin install beagleterm@beagleterm
  ```

- **From the command line, on any host, offline:** `beaglectl plugin install` writes out the copy `beaglectl` carries (so it always matches that `beaglectl`) and registers it with Claude Code. `beaglectl agents setup --agent codex` (or `opencode`, `gemini`, `copilot`, `all`) registers the MCP server and skills with those CLIs instead; add `--dry-run` to preview. Both keep your existing config and save a backup first.

The plugin talks to the session server through `beaglectl`, so it does something only on a machine where BeagleTerm's session server runs.

[Agents in BeagleTerm](../agents-in-beagleterm/) shows what an agent with the plugin puts in front of you: questions, notices, panels, the browser and the editor.
