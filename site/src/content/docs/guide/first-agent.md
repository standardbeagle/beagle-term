---
title: Run your first coding agent
description: Open a repository in BeagleTerm, start Claude Code with /claude, answer a permission prompt, and close the window without stopping it, then try /acp, shell CLIs, and BeagleTerm's tools.
head:
  - tag: title
    content: Run your first coding agent in a persistent BeagleTerm chat
---

A background **session server** owns your coding-assistant chats in BeagleTerm while the window only displays them, so closing the app doesn't stop their work. This guide walks through one Claude Code session from start to finish, then covers `/acp`, shell CLIs, and BeagleTerm's tools.

## Before you start

BeagleTerm ships no AI model, sells no access, and stores no sign-in, so install and sign in to Claude Code where the session runs. Chats need a session server on that host—a local tab, `/wsl`, or a Linux x64 `/workspace user@host` (`/ssh` and `/docker` open only a terminal and can't hold a chat).

1. Open a tab. Each sidebar tab is a **desktop** with terminals, chats, and a **command bar** at the bottom by default (a setting moves it to the top). Type `/` for slash commands.
2. In the desktop's terminal, check `claude` and sign in with `/login` (skip `claude` if already signed in):

   ```bash
   claude --version
   claude
   ```

   After signing in, leave Claude (`/exit`) to return to the command bar.

## Start `/claude` on a repository

Running `/claude` in the command bar starts Claude Code in the session server and opens a chat panel. Any text after `/claude` becomes your first prompt.

1. The command bar is a shell prompt; `cd` into a repository there.
2. Start with a read-only prompt:

   ```text
   /claude List the build scripts in this repo and explain what each one does.
   ```

A chat panel opens and streams Claude's reply alongside its tool calls. Reading files and other harmless calls often finish without asking permission, depending on Claude Code's settings and mode.

### If `/claude` doesn't start

If the chat says `Could not start Claude: ...`, check `PATH`. On Linux and WSL, the session server reads your login shell's `PATH` once when first needed (`~/.bashrc` counts, and binaries in existing folders work right away). For a new `PATH` folder, restart the session server (restarting the host works too). Restarting ends running agents, though their chats stay resumable. On Windows, it reads User and Machine `PATH` each time an agent starts. If you aren't signed in, the chat shows the refused message with a **Sign in** button.

## Find and answer a permission prompt

Send a follow-up in the same chat to trigger a permission card and give Claude a few minutes of work:

```text
Run this repo's test suite, then summarize the results and the five most recent git commits.
```

Claude pauses on a **Permission Request** card with **Approve** and **Deny**, and sometimes **Accept edits for this session** or **Always allow**. If Claude proposes a plan first, it shows a **Claude has a plan** card with **Approve and accept edits**, **Approve and ask for each edit**, and **Change the plan…**.

<!-- SCREENSHOT: agent-chat-permission-prompt.png | Agent chat panel showing a Permission Request card with Tool, Path, Deny, and Approve buttons, 1280x800, active Claude Code session -->

Look at the card's command, then click **Approve**. If no card appears, Claude didn't need to ask for this step. Check the chat to see whether the tests run.

## Close the window and reattach to the agent

Because the session server owns the chat, closing the window, reloading, detaching the tab, or losing a VPN link doesn't stop the agent.

1. While the tests run, close BeagleTerm—or click the command bar and press `Ctrl+W` to detach that desktop. If your tests finish too quickly, ask Claude for a full build so it's still busy when you close.
2. Reopen BeagleTerm, or reattach the tab from **Closed here** in the left sidebar.

Your chat returns with its output replayed. Claude may still be working, paused on another **Permission Request** card, or done with the summary.

### Park an agent in the dock

Click an open chat's `×` to park it in the **dock**, the right-hand strip of cards (`Ctrl+Shift+D` or a terminal tile's `×` docks a terminal). Click the card to bring it back. A dock card's `×` asks before ending the agent.

When an agent waits for you, BeagleTerm signals without stealing focus: its dock card shows **Needs you** with a colored activity ring, its desktop tab lights up unless it's in front in a focused window, and your OS notifies you when BeagleTerm isn't focused (sound is off by default). The [**Inbox**](../inbox/) (beta) lists waiting items under **Needs you**, docked or not, with **Open the chat** for a chat or **Go to terminal** for a terminal. Press `Ctrl+Alt+J` to jump to the next waiting item.

<!-- SCREENSHOT: dock-card-needs-input.png | Right-hand dock showing a docked agent card with its activity ring in needs-input state and a live miniature of its output, 1280x800 -->

### What stops the agent

Pressing `Ctrl+C` during a turn only cancels that turn. An agent keeps running until one of these ends it:

- Clicking **Shut down** or `×` on its dock card, or shutting down its desktop; BeagleTerm asks first and names what stops.
- Pressing `Ctrl+C` twice within 1.5 seconds in an idle chat with an empty input and nothing selected.
- Stopping or restarting the session server, or rebooting the host.
- A Windows beta in-app update, which stops the local session server and ends local agents.
- A live session-server upgrade on an `/acp` chat (BeagleTerm asks first; `/claude` chats keep running or resume).

After a stop, the chat reopens read-only with its saved transcript on that host. It shows **Resume** when the conversation can continue (Claude Code and ACP agents that support loading a session), or **Start over** when it can't; if the provider refuses, a new conversation starts. See [how persistence and resume work](../features/persistence/).

## Use another agent with `/acp`

For assistants that speak the Agent Client Protocol (ACP), `/acp` opens the same persistent chat panel. Five CLIs have built-in shorthands. If one isn't installed, BeagleTerm prints install and sign-in steps:

| Command | Assistant | Runs |
| --- | --- | --- |
| `/acp copilot` | GitHub Copilot CLI | `copilot --acp --stdio` |
| `/acp agy` | Google Antigravity | `agy acp` |
| `/acp opencode` | opencode | `opencode acp` |
| `/acp codex` | Codex | `codex-acp` |
| `/acp cursor` | Cursor CLI | `agent acp` |

Install Copilot with `npm install -g @github/copilot`, `winget install GitHub.Copilot`, or `brew install --cask copilot-cli`, then run `copilot` once and sign in with `/login`. Codex chats need `npm install -g @agentclientprotocol/codex-acp`; plain `codex` runs at a prompt.

Any other command after `/acp` is run as written. It has to speak ACP over standard input and output. `/acp claude` tells you to use `/claude`. Bare `/acp` runs `BEAGLE_ACP_COMMAND` if set, or opens a picker preselected to the project's last agent (else `opencode`) without starting anything until you choose.

Each `/acp` chat shows the agent's options and a header permission menu: **Ask**, **Accept edits**, **BeagleTerm reviews**, and **Allow all**. Only you can pick **BeagleTerm reviews** or **Allow all**. A recognized flag like `--yolo` after a built-in name also selects **Allow all**, while custom commands pass flags through. **BeagleTerm reviews** uses rules—not a model—to allow clear in-project reads, edits, builds, and tests while asking about the rest. It isn't a sandbox, because agents can still act without asking.

To approve `/acp` prompts from your phone, [pair a phone over Tailscale](../features/phone-access/) and turn on **Agent chats** in **Settings > Remote access**. `/claude` prompts are answered in the window only.

## Alternative: run the CLI at a shell prompt

At a shell prompt, the session server spots common CLIs on Windows and Linux (including `claude`, `codex`, `gemini`, `copilot`, and `agy`) and tracks **Working** and **Ready** from recent output. Only Claude Code, Codex CLI, and Gemini CLI are read on screen for **Needs you**; Copilot CLI and other prompt CLIs aren't, `agy` self-reports, and local macOS sessions rely on self-reports only.

For hook-based updates instead of screen reading, run `bctl hooks install claude` (or `codex` or `gemini`, with `--dry-run` to preview; each saves a backup). Claude Code doesn't need hooks when BeagleTerm's plugin is loaded, shell hooks don't work on native Windows (no `/dev/tty`), and the Codex hook only reports turn completion.

## Give the agent BeagleTerm's tools

BeagleTerm's plugin and MCP server (`bctl mcp`, which exposes BeagleTerm's tools to assistants) let an assistant read terminals, split panes, post notices and questions, open browser panels, run work in the session server, and message other assistants.

The `/claude` chat in this guide already has those tools on Claude Code 2.1.280 or later. Because the session server starts `/claude` chats and BeagleTerm terminals with the same environment, Claude Code loads the plugin automatically with no install or config change. Turn it off in **Settings > Add-ons**, with `BEAGLE_AGENT_PLUGIN=off`, or with `"enabledPlugins": {"beagleterm@inline": false}` in Claude Code's settings.

The session server offers `/acp` chats `bctl mcp`. Using it is up to the agent. **Settings > Add-ons** and `BEAGLE_AGENT_PLUGIN=off` turn it off (`enabledPlugins` is Claude Code only). Because `/acp` chats run outside a terminal, tools needing one (such as panels) return `no-identity`, while notices, questions, and messages work.

Codex, opencode, and Copilot CLI get the tools in a BeagleTerm terminal with no setup, and a card asks once before BeagleTerm adds them to Gemini CLI ([all agents](../agents/plugin/#other-agents-in-a-terminal)). To add the skills too, or to use them outside BeagleTerm, run `bctl agents setup --agent <name>` once (`--dry-run` previews):

```bash
bctl agents setup --agent codex
```

That adds `bctl mcp` to the CLI's config and copies 17 skills into `~/.agents/skills/` (re-running reports your setup is current). Without `--agent`, it lists CLIs on `PATH` without writing. Check status with `bctl agents status` and remove with `bctl agents remove --agent codex`.

For Claude Code outside BeagleTerm, run these inside Claude Code (or `bctl plugin install` offline):

```text
/plugin marketplace add standardbeagle/beagle-term
/plugin install beagleterm@beagleterm
```

See [Agent plugin and MCP server](../agents/plugin/) for every setup option and [Agents in BeagleTerm](../features/agents-in-beagleterm/) for what these tools can put in the window.
