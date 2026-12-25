---
title: Run your first coding agent
description: Start Claude Code or an ACP agent (GitHub Copilot CLI, Antigravity, opencode, Codex, Cursor) as a chat the session server owns, answer its permission prompt, and close the window without losing the chat.
head:
  - tag: title
    content: Run your first coding agent in a persistent BeagleTerm chat
---

Run your first coding agent in BeagleTerm with `/claude` or `/acp`. The chat runs in the session server, not the window, so you can close BeagleTerm while the agent works. Reopen it to see the agent's output replayed and answer anything it asked.

## Before you start

BeagleTerm hosts coding agents you bring; it includes no AI model and no account of its own.

1. Install the agent CLI (`claude`, or an ACP agent such as `copilot`, `agy`, `opencode`, `codex-acp`, or Cursor's `agent`) and sign in on the machine that will run the session. For a WSL or SSH workspace, that is the Linux x64 host where your code lives, not the desktop client.
2. Make sure the CLI binary is reachable from the session server's `PATH`. On Linux and WSL hosts, the session server asks your interactive shell once for its `PATH`, so entries added in `~/.bashrc` count. On Windows it reads the current User and Machine `PATH`. Check from a BeagleTerm tab with `claude --version` (or your agent's binary).

To choose the default agent for bare `/acp`, set `BEAGLE_ACP_COMMAND`.

## Start a chat with `/claude` or `/acp`

Type a slash command in a local tab, a `/wsl` tab, or an SSH workspace opened with `/workspace user@host`. Raw `/ssh` and `/docker` connections put no session server on the remote host, so they cannot hold a chat.

| Command | What it opens |
| --- | --- |
| `/claude [prompt]` | Claude Code CLI driven over its streaming JSON protocol. |
| `/acp [agent]` | An Agent Client Protocol agent. Built in: `/acp copilot` (GitHub Copilot CLI), `/acp agy` (Antigravity), `/acp opencode`, `/acp codex` (through `codex-acp`), `/acp cursor` (Cursor CLI); any other ACP command runs as written. Bare `/acp` runs `BEAGLE_ACP_COMMAND` when set. Otherwise it opens an agent picker with this project's last agent preselected (else `opencode`); nothing starts until you choose. |

For example, open a repository tab and run:

```text
/claude List the build scripts in this repo and explain what each one does.
```

Both open the same chat panel, with inline tool calls and permission prompts. A read-only task like this one may finish without asking permission; if it does, go on to [closing the window](#close-the-window-and-reattach-to-the-agent).

## Alternative: run the CLI at a shell prompt

If you prefer a bare CLI to a chat panel and run an agent CLI directly in a BeagleTerm terminal, the session server recognises it among the shell's child processes on Windows and Linux hosts (including when launched through Node or Python):

`claude`, `codex`, `gemini`, `opencode`, `copilot`, `kimi`, `goose`, `aider`, `amp`, `crush`, `cursor-agent`, `qwen`, and `agy`.

Recognised CLIs report `working` or `ready` from recent output, and Claude Code, Codex CLI, and Gemini CLI also switch to `needs-input` when an approval prompt is on screen. On a macOS client's local sessions, detection falls back to self-reports.

For explicit state reporting without screen matching, install BeagleTerm's hooks for Claude Code, Codex, or Gemini:

```bash
bctl hooks install claude --dry-run
bctl hooks install claude
```

`hooks install` merges into the CLI's settings, keeps your existing config, and writes a backup first. Self-reports (hooks or OSC 7501) always take precedence over screen detection.

## Find and answer a permission prompt

When the agent asks to run a tool or edit a file, a permission prompt appears in the chat. In a `/claude` chat it is a **Permission Request** card with **Approve** and **Deny**. An ACP agent shows the options it sent.

<!-- SCREENSHOT: agent-chat-permission-prompt.png | Agent chat panel showing a Permission Request card with Tool, Path, Deny, and Approve buttons, 1280x800, active Claude Code session -->

If you switch to another desktop or park the process in the dock (`Ctrl+Shift+D`), BeagleTerm surfaces the prompt without interrupting where you are typing:

- In the dock, the card's activity ring shows `needs-input` (**Needs you**).
- The desktop tab lights up if another tab is active. If the window lacks focus, an operating-system notification fires too.
- The [**Inbox**](../inbox/) in the left sidebar lists the item under **Needs you**, with **Open** (for chats) or **Go to terminal** (for terminal CLIs). Press `Ctrl+Alt+J` to jump straight to the next item that needs you.

<!-- SCREENSHOT: dock-card-needs-input.png | Right-hand dock showing a docked agent card with its activity ring in needs-input state and a live miniature of its output, 1280x800 -->

To answer agent questions and Inbox cards away from your desk, [pair a phone over Tailscale](../features/phone-access/). A permission prompt inside a `/claude` or `/acp` chat is the exception: you answer it in the chat panel on the desktop, not from the phone.

## Close the window and reattach to the agent

1. Send the agent a task that takes a moment, then close the BeagleTerm window (or close the desktop's tab with `Ctrl+W`, which detaches it).
2. Reopen BeagleTerm. If you closed only the tab, reattach the desktop from **Closed here**, the list of detached desktops in the left sidebar.

The chat reattaches with its buffered output replayed and the agent still running.

### What stops the agent

- **Closing the chat** with its close button docks the chat and leaves the agent running. To stop the agent, press `Ctrl+C` twice within 1.5 seconds while the chat is idle, the input is empty, and no text is selected. You can also use **Shut down** on the dock card or shut down the desktop.
- **A session-server restart** stops running processes. The chat reopens read-only with its saved transcript.
- **Resume or Start over:** after a restart the button reads **Resume** when the conversation can continue (Claude Code and ACP agents that advertise `loadSession`) and **Start over** otherwise. If the provider refuses to resume, BeagleTerm starts a fresh session instead.

See [how persistence and resume work](../features/persistence/).

## Give the agent BeagleTerm's tools

The `beagleterm` agent plugin gives a coding agent skills and an MCP server (`bctl mcp`) so it can list and read terminals, split panes, post notices and option cards to your Inbox, run background operations, and message other agents.

- **Inside a BeagleTerm terminal:** nothing to install. The session server exports the plugin path in `CLAUDE_CODE_PLUGIN_DIRS`, so Claude Code loads it automatically without modifying your config. Set `BEAGLE_AGENT_PLUGIN=off` to disable it.
- **In Claude Code outside BeagleTerm:**

  ```text
  /plugin marketplace add standardbeagle/beagle-term
  /plugin install beagleterm@beagleterm
  ```

- **Offline or with other CLIs:** run `bctl plugin install` for Claude Code, or `bctl agents setup --agent codex` (also accepts `opencode`, `gemini`, `copilot`, or `all`; add `--dry-run` to preview).

Continue with [Agent plugin and MCP server](../agents/plugin/) for every install option and [Agents in BeagleTerm](../features/agents-in-beagleterm/) to see what an agent with the plugin can put in the window.
