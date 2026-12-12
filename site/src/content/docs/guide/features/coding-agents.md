---
title: Coding agents
description: Run coding agents (Claude Code, GitHub Copilot, ACP) as chats the session server owns. They survive reloads, raise attention when they need you, and can resume.
head:
  - tag: title
    content: Coding agents - Claude Code, Copilot, ACP | BeagleTerm
---

BeagleTerm runs Claude Code, GitHub Copilot, and Agent Client Protocol (ACP) coding agents as chat panels owned by the session server, and tracks bare agent CLIs you start at a shell prompt. Chats survive window reloads, run on remote WSL or SSH hosts beside your code, and raise attention when they need input.

## Start a chat

Type any of these slash commands in the command bar. Text after `/claude` or `/pilot` becomes the first prompt.

| Command | Agent | How BeagleTerm runs it |
| --- | --- | --- |
| `/claude [prompt]` | Claude Code | Runs the `claude` CLI over its streaming JSON protocol. |
| `/pilot [prompt]` | GitHub Copilot | Connects through the GitHub Copilot SDK and `copilot` CLI. There is no `/copilot` command. |
| `/acp [agent [args]]` | Any ACP agent | Launches an Agent Client Protocol CLI, adding activation flags for known agents (`opencode` → `opencode acp`, `gemini` → `--experimental-acp`, `goose` → `goose acp`) and passing any flags you type verbatim. Bare `/acp` uses `BEAGLE_ACP_COMMAND`, else `opencode`. |

The agent CLI must be installed on the machine that runs the session. In a `/wsl` tab or an SSH workspace opened with `/workspace user@host`, `/claude` runs the CLI on that remote host, not on your desktop machine. Raw `/ssh` connections have no session server and cannot hold a chat. The session server reads `PATH` from your interactive shell once and applies it to everything it starts, so a CLI you add to `PATH` in `~/.bashrc` is found. On Windows it reads the current User and Machine `PATH` instead. If the CLI is still not found, check with `claude --version` (or your agent's binary) in a BeagleTerm tab, or point `/pilot` at a specific binary with `BEAGLE_COPILOT_PATH`.

All three share one chat interface with permission prompts and the same activity ring and attention behaviour as terminals. BeagleTerm also provides one-shot inline text commands (`/summarize`, `/explain`, `/fix`, `/translate`, `/rewrite`, `/extract`), each answered by a GitHub Copilot session in the terminal's output. Type `/` in the command bar to list every registered slash command.

<!-- SCREENSHOT: coding-agent-chat.png | Claude Code chat panel open beside a terminal with a permission prompt visible and the dock card showing needs-input, 1440x900 -->

## What keeps running when you close the window

Each agent chat runs inside the session server, not inside the desktop window:

- Reloading the window, closing it, or losing a VPN link detaches the chat without stopping the agent. Output buffers on the server and replays when you reattach.
- The chat's close button ends the agent. So do shutting down its desktop and a session-server restart (see below).
- A permission prompt in a docked chat or terminal raises `needs-input` on its dock card and appears in the [Inbox](../../inbox/). When you are on another tab or the window lacks focus, it also lights the desktop tab, so you can find the chat from anywhere and answer it.

See [Persistence](../persistence/) for what survives a disconnect versus a server restart.

## Agent CLIs started at a shell prompt

You do not have to use a chat slash command to get status tracking. When you start a bare agent CLI in any terminal, the session server looks for `claude`, `codex`, `gemini`, `opencode`, `copilot`, `kimi`, `goose`, `aider`, `amp`, `crush`, `cursor-agent`, `qwen`, or `agy` among the shell's child processes (including when hosted by a Node or Python launcher).

- Every recognised agent reports `working` or `ready` based on how recently it wrote output.
- Claude Code, Codex CLI, and Gemini CLI also report `needs-input` when an approval prompt or question dialog is on screen.
- Self-reports from hooks or `OSC 7501` take precedence over screen detection.
- Process-list detection runs on Windows and Linux hosts. On a macOS client's local sessions, detection falls back to self-reports.

To make Claude Code, Codex CLI, or Gemini CLI report state directly through hooks:

```bash
beaglectl hooks print claude              # inspect the config (claude, codex, or gemini)
beaglectl hooks install claude --dry-run  # preview merged settings
beaglectl hooks install claude            # merge into settings and save a .beagle-bak-* backup
beaglectl activity report --state working # set a terminal's state by hand
```

For the full escape-sequence and hook specification, see [Telling BeagleTerm what your CLI is doing](../../../docs/guides/ai-cli-hooks/).

## Resume after a session-server restart

A session-server restart ends running agent processes. Their transcripts stay on disk on the host that ran them. When you reopen the desktop:

- The chat opens read-only with its recorded conversation replayed.
- Selecting **Resume** continues the provider's conversation in a new process where the provider supports it: Claude Code (via `--resume`), GitHub Copilot, and ACP agents that advertise `loadSession`.
- Where there is nothing to resume, the button reads **Start over** and starts a fresh conversation. A provider that refuses a resume also falls back to a fresh session.

## What BeagleTerm does not provide

BeagleTerm hosts agents you bring. It does not ship an AI model, sell model access, or store provider API keys for agent chats. You install each agent CLI and sign in with that provider's own account (for example, signing in with `claude` or the `copilot` CLI directly). See [BeagleTerm and coding-agent CLIs](../../../compare/agent-clis/) for how BeagleTerm fits around each CLI.

## The agent plugin

To let a coding agent read terminals, split panes, post question cards to your Inbox, open browser panels, or run background operations, use the `beagleterm` plugin and `beaglectl mcp` server. Inside a BeagleTerm terminal, Claude Code loads it with no install step. See [Agent plugin and MCP server](../../agents/plugin/) to install it elsewhere (Claude Code, Codex, opencode, Gemini CLI, and Copilot CLI), [MCP tools](../../reference/mcp-tools/) for the full tool list, and [Agents in BeagleTerm](../agents-in-beagleterm/) for what an agent with the plugin shows in the window.

## Scripting the app

BeagleTerm exposes a local JSON-RPC control socket for `beaglectl` commands that talk to the running window: `exec`, `var`, `list`, `status`, `widget <id>`, `report`, `send`, and `term split` without `--template`. They find it through `BEAGLE_CONTROL_SOCKET` and `BEAGLE_CONTROL_KEY`, which BeagleTerm exports into its terminals. Elsewhere they read the `control.json` file the app writes to its state directory, `~/.local/state/beagle-term/` under your home folder by default (on Windows too); `beaglectl paths` prints the directory. See [beaglectl commands](../../reference/beaglectl/) for every verb and [Environment variables](../../reference/environment/) for the socket variables.
