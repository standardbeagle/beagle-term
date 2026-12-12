---
title: Run your first coding agent
description: Start Claude Code, GitHub Copilot or an ACP agent as a chat the session server owns, answer its permission prompt, and close the window without losing the chat.
head:
  - tag: title
    content: Run your first coding agent in a persistent BeagleTerm chat
---

Start Claude Code, GitHub Copilot, or an ACP agent in BeagleTerm and the session server owns the chat instead of the window. Reload or close BeagleTerm while the agent is working and it keeps running, raises attention when it needs input, and replays its output when you return.

## Before you start

BeagleTerm hosts coding agents you bring; it includes no AI model and no account of its own.

1. Install the agent CLI (`claude`, `copilot`, or an ACP agent such as `opencode`, `gemini`, or `goose`) and sign in on the machine that will run the session. For a WSL or SSH tab, that is the remote host where your code lives, not the desktop client.
2. Make sure the CLI binary is reachable from the session server's `PATH`. The session server starts non-interactively and takes its `PATH` from your interactive shell, including what `~/.bashrc` adds. On Windows it reads the current User and Machine `PATH`. Check from a BeagleTerm tab with `claude --version` (or your agent's binary).

If your Copilot binary lives outside the session server's `PATH`, set `BEAGLE_COPILOT_PATH`. To choose the default agent for bare `/acp`, set `BEAGLE_ACP_COMMAND`.

## Start a chat with `/claude`, `/pilot`, or `/acp`

Type a slash command in a local tab, a `/wsl` tab, or an SSH workspace opened with `/workspace user@host`. Raw `/ssh` connections have no session server, so they cannot hold a chat:

| Command | What it opens |
| --- | --- |
| `/claude [prompt]` | Claude Code CLI driven over its streaming JSON protocol. |
| `/pilot [prompt]` | GitHub Copilot chat through the Copilot SDK. (There is no `/copilot` command.) |
| `/acp [agent]` | Any Agent Client Protocol agent, such as `opencode`, `gemini` (`--experimental-acp`), or `goose`. Bare `/acp` uses `BEAGLE_ACP_COMMAND`, else `opencode`. |

For example, open a repository tab and run:

```text
/claude List the build scripts in this repo and explain what each one does.
```

All three commands share the same chat panel with inline tool calls, permission prompts, and the same activity ring and attention behaviour as terminals.

## Or run the CLI at a shell prompt

You do not have to use a chat panel. If you run an agent CLI directly in a BeagleTerm terminal, the session server recognises it among the shell's child processes on Windows and Linux hosts (including when launched through Node or Python):

`claude`, `codex`, `gemini`, `opencode`, `copilot`, `kimi`, `goose`, `aider`, `amp`, `crush`, `cursor-agent`, `qwen`, and `agy`.

Recognised CLIs report `working` or `ready` from recent output, and Claude Code, Codex CLI, and Gemini CLI also switch to `needs-input` when an approval prompt is on screen. On a macOS client's local sessions, detection falls back to self-reports.

For explicit state reporting without screen matching, install BeagleTerm's hooks for Claude Code, Codex, or Gemini:

```bash
beaglectl hooks install claude --dry-run
beaglectl hooks install claude
```

`hooks install` merges into the CLI's settings, keeps your existing config, and writes a backup first. Self-reports (hooks or OSC 7501) always take precedence over screen detection.

## Find and answer a permission prompt

When the agent asks to run a tool or edit a file, a permission prompt appears in the chat. In a `/claude` chat it is a **Permission Request** card with **Approve** and **Deny**. In `/pilot` the buttons are **Allow**, **Deny**, and **Deny and stop**. An ACP agent shows the options it sent.

<!-- SCREENSHOT: agent-chat-permission-prompt.png | Agent chat panel showing a Permission Request card with Tool, Path, Deny, and Approve buttons, 1280x800, active Claude Code session -->

If you switch to another desktop or park the process in the dock (`Ctrl+Shift+D`), BeagleTerm surfaces the prompt without interrupting where you are typing:

- The card's activity ring turns `needs-input` in the dock.
- The desktop tab raises attention, and an operating-system notification fires if you are looking elsewhere.
- The **Inbox** lens in the left sidebar lists the item under **Needs you**, with **Open** (for chats) or **Go to terminal** (for terminal CLIs). Press `Ctrl+Alt+J` to jump straight to the next item that needs you.

<!-- SCREENSHOT: dock-card-needs-input.png | Right-hand dock showing a docked agent card with its activity ring in needs-input state and a live miniature of its output, 1280x800 -->

To answer agent questions and Inbox cards away from your desk, [pair a phone over Tailscale](../features/phone-access/). A permission prompt inside a `/claude`, `/pilot`, or `/acp` chat is answered in the chat itself.

## Close the window and reattach to the agent

1. Send the agent a task that takes a moment, then close the BeagleTerm window (or close the desktop's tab with `Ctrl+W`, which detaches it).
2. Reopen BeagleTerm (or reattach the desktop from **Closed here** in the left sidebar).

The chat reattaches with its buffered output replayed and the agent still running.

**What ends the agent:** clicking the chat's close button stops the agent process. A session-server restart also stops running processes, but the chat reopens read-only with its saved transcript. Its button reads **Resume** when the conversation can be continued (Claude Code, GitHub Copilot, and ACP agents that advertise `loadSession`) and **Start over** otherwise. A provider that refuses a resume gets a fresh session. See [how persistence and resume work](../features/persistence/).

## Give the agent BeagleTerm's tools

The `beagleterm` agent plugin gives a coding agent skills and an MCP server (`beaglectl mcp`) so it can list and read terminals, split panes, post notices and option cards to your Inbox, run background operations, and message other agents.

- **Inside a BeagleTerm terminal:** nothing to install. The session server exports the plugin path in `CLAUDE_CODE_PLUGIN_DIRS`, so Claude Code loads it automatically without modifying your config. Set `BEAGLE_AGENT_PLUGIN=off` to disable it.
- **In Claude Code outside BeagleTerm:**

  ```text
  /plugin marketplace add standardbeagle/beagle-term
  /plugin install beagleterm@beagleterm
  ```

- **Offline or with other CLIs:** run `beaglectl plugin install` for Claude Code, or `beaglectl agents setup --agent codex` (also accepts `opencode`, `gemini`, `copilot`, or `all`; add `--dry-run` to preview).

Continue with [Agent plugin and MCP server](../agents/plugin/) for every install option and [Agents in BeagleTerm](../features/agents-in-beagleterm/) to see what an agent with the plugin can put in the window.
