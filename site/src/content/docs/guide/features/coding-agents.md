---
title: Coding agents
description: Run Claude Code and ACP coding agents (GitHub Copilot CLI, Antigravity, opencode, Codex, Cursor) as chats the session server owns. They survive reloads, wait in your Inbox when they need you, and resume.
head:
  - tag: title
    content: Coding agents - Claude Code and ACP agents | BeagleTerm
---

Your coding agents keep running when you close the BeagleTerm window, until the session server itself restarts. Start Claude Code with `/claude`, or an Agent Client Protocol (ACP) agent with `/acp`: GitHub Copilot CLI, Antigravity, opencode, Codex, Cursor, or any other. The chat runs in the session server, on your machine or on a WSL or SSH host beside your code. Agent CLIs you start at a shell prompt, such as Codex CLI or Gemini CLI, are tracked too. When BeagleTerm sees that an agent needs input, the agent shows in the [Inbox](../../inbox/).

## Start a chat

Type any of these slash commands in the command bar. Text after `/claude` becomes the first prompt.

| Command | Agent | How BeagleTerm runs it |
| --- | --- | --- |
| `/claude [prompt]` | Claude Code | Runs the `claude` CLI over its streaming JSON protocol. |
| `/acp [agent [args]]` | Any ACP agent | Starts an ACP CLI. For the built-in agents below it adds the flags that put it into ACP mode. Explicit arguments pass through unchanged except for recognized permission-bypass flags, which BeagleTerm removes and interprets as a request for the chat's **Allow all** permission level. Bare `/acp` runs `BEAGLE_ACP_COMMAND` if set; otherwise it opens an agent picker with the project's last agent preselected (else `opencode`), and starts nothing until you choose. |

`/acp` knows five agents by name:

| Agent | Runs |
| --- | --- |
| `/acp copilot` | GitHub Copilot CLI: `copilot --acp --stdio` |
| `/acp agy` | Google Antigravity CLI: `agy acp` |
| `/acp opencode` | opencode: `opencode acp` (preselected in the `/acp` picker when this project has no last agent) |
| `/acp codex` | Codex, through the official adapter: `codex-acp` |
| `/acp cursor` | Cursor CLI: `agent acp` |

Anything else after `/acp` runs as written, so any ACP agent works: `/acp my-agent`, or `/acp my-agent --serve` with its own flags. Gemini CLI is end-of-life (Antigravity replaced it); use `/acp agy`. There is no `/pilot` or `/copilot` command; GitHub Copilot is `/acp copilot`.

Where the CLI must be installed, and what to do when it is not found:

- **Install it where the session runs.** In a `/wsl` tab or an SSH workspace opened with `/workspace user@host`, the chat runs the CLI on that Linux x64 host, not on your desktop machine. Raw `/ssh` connections put no session server on the remote host and cannot hold a chat.
- **`PATH`.** On Linux and WSL hosts, the session server asks your interactive shell for `PATH` once and applies it to everything it starts, so entries added in `~/.bashrc` count. On Windows it reads the current User and Machine `PATH`.
- **Not found?** For a built-in `/acp` agent, the chat says how to install it and sign in (for Copilot CLI: `npm install -g @github/copilot`, or `winget install GitHub.Copilot` / `brew install --cask copilot-cli`, then run `copilot` and `/login`). Otherwise run `claude --version` (or your agent's binary) in a BeagleTerm tab on the same host.

Both use the same chat panel, with permission prompts and the same [activity states](../../inbox/#the-five-states-and-their-order) as terminals.

An agent's question, or a plan it wants to carry out, always waits for you, at every permission level. Below **Allow all**, BeagleTerm also sets up Codex and opencode so that they ask before they act; if an agent can't be set up that way, the chat's header says that it may not ask.

Type `/` in the command bar to list every registered slash command. A Copilot chat recorded by an older BeagleTerm (which ran the Copilot SDK behind `/pilot`) reopens read-only from its transcript, with a button to start an `/acp copilot` chat.

<!-- SCREENSHOT: coding-agent-chat.png | Claude Code chat panel open beside a terminal with a permission prompt visible and the dock card showing needs-input, 1440x900 -->

## What keeps running when you close the window

Each agent chat runs inside the session server, not inside the desktop window:

- **Reloading or closing the window, closing the desktop tab, or losing a VPN link** detaches the chat without stopping the agent. Output buffers on the server and replays when you reattach. A closed tab waits under **Closed here**, the left sidebar's list of desktops detached from this window.
- **The chat's close button (×)** closes the view only: the agent keeps running as a card on the dock. A terminal or shell tile's × does the same for what it is running.
- **Shut down on the dock card, `Ctrl+C` twice in an idle chat, or shutting down its desktop** ends the agent. Shut down asks once, naming what ends.
- **A session-server restart** ends the process; see [Resume after a session-server restart](#resume-after-a-session-server-restart).

When an agent needs you, a permission prompt in a docked chat or terminal raises `needs-input` on its dock card and appears in the [Inbox](../../inbox/). When you are on another tab or the window lacks focus, it also lights the desktop tab, so you can find the chat from anywhere and answer it.

See [Persistence](../persistence/) for what survives a disconnect versus a server restart.

## Agent CLIs started at a shell prompt

You do not have to use a chat slash command to get status tracking. When you start a bare agent CLI in any terminal, the session server looks for `claude`, `codex`, `gemini`, `opencode`, `copilot`, `kimi`, `goose`, `aider`, `amp`, `crush`, `cursor-agent`, `qwen`, `agy`, `droid`, `pi`, `atomic`, or `kiro-cli` among the shell's child processes (including when hosted by a Node or Python launcher).

- BeagleTerm infers `working` or `ready` for every recognised agent from how recently it wrote output. `bctl` and hooks call `ready` by its wire name, `idle`.
- Most of these agents report their own state (`OSC 7501`), with nothing to set up: Claude Code, Codex CLI, Antigravity, Copilot CLI, opencode 2, Qwen Code, Goose, Crush, Kimi, Pi, Atomic, Factory Droid, Amp, and Kiro. Their word takes precedence over everything below.
- For Claude Code, Codex CLI, Gemini CLI, and opencode, an approval prompt or question dialog on screen also shows as `needs-input`.
- When an agent that does not report its state sends a desktop notification or rings the bell, it shows as `needs-input`, never as done.
- Process-list detection runs on Windows and Linux hosts. On a macOS client's local sessions, detection falls back to self-reports.

To make Claude Code, Codex CLI, or Gemini CLI report state directly through hooks:

```bash
bctl hooks print claude              # inspect the config (claude, codex, or gemini)
bctl hooks install claude --dry-run  # preview merged settings
bctl hooks install claude            # merge into settings and save a .beagle-bak-* backup
bctl activity report --state working # set a terminal's state by hand
```

For the full escape-sequence and hook specification, see [Telling BeagleTerm what your CLI is doing](../../../docs/guides/ai-cli-hooks/).

## Resume after a session-server restart

A session-server restart ends running agent processes. Their transcripts stay on disk on the host that ran them. When you reopen the desktop:

- The chat opens read-only with its recorded conversation replayed.
- Selecting **Resume** continues the provider's conversation in a new process where the provider supports it: Claude Code (via `--resume`) and ACP agents that advertise `loadSession`.
- Where there is nothing to resume, the button reads **Start over** and starts a fresh conversation. A provider that refuses a resume also falls back to a fresh session.

## What BeagleTerm does not provide

BeagleTerm hosts agents you bring. It does not ship an AI model, sell model access, or store provider API keys for agent chats. You install each agent CLI and sign in with that provider's own account (for example, signing in with `claude` or the `copilot` CLI directly). See [BeagleTerm and coding-agent CLIs](../../../compare/agent-clis/) for how BeagleTerm fits around each CLI.

## The agent plugin

To let a coding agent read terminals, split panes, post question cards to your Inbox, open browser panels, or run background operations, use the `beagleterm` plugin and `bctl mcp` server. Inside a BeagleTerm terminal, Claude Code loads it with no install step.

- [Agent plugin and MCP server](../../agents/plugin/): install it elsewhere for Claude Code, Codex, opencode, Gemini CLI, or Copilot CLI.
- [MCP tools](../../reference/mcp-tools/): the full tool list.
- [Agents in BeagleTerm](../agents-in-beagleterm/): what an agent with the plugin shows in the window.

## Script the running window

For a hook or script that drives the open window without MCP, a few `bctl` commands (`exec`, `var`, `list`, `status`, `widget <id>`, `report`, `send`, and `term split` without `--template`) talk to the running window through a local control socket. See [how bctl finds the server and the window](../../reference/bctl/#where-it-is-installed-and-how-it-finds-the-server) and [Environment variables](../../reference/environment/) for the socket variables.
