---
title: Coding agents
description: Run Claude Code, ACP agents (GitHub Copilot CLI, Antigravity, opencode, Codex, Cursor), and shell-prompt CLIs in BeagleTerm. See which agent is waiting, set permission levels, keep chats running, and resume after restarts.
head:
  - tag: title
    content: Coding agents - Claude Code and ACP agents | BeagleTerm
---

BeagleTerm runs coding agents in a background **session server**, so closing the window leaves them running. Each sidebar tab is a **desktop** with its own console, terminals, and chats, and BeagleTerm shows which agent waits for your approval.

To start a Claude Code chat, run `/claude` with a prompt in the **command bar** (the input line at the bottom of the console by default; a setting moves it to the top):

```text
/claude explain what this project does
```

A chat panel opens on your desktop and streams Claude's text and tool calls. You can also start Agent Client Protocol (ACP) agents with `/acp`, or run a CLI at a shell prompt.

When an agent waits for approval, its card in the right-hand **dock** (where parked chats and terminals sit) shows **Needs you** with a colored ring. Its desktop tab lights up unless it's in front in a focused window. When BeagleTerm isn't focused, your OS also notifies you (sound is off by default). `Ctrl+Alt+J` jumps to the next waiting item. BeagleTerm knows for certain when an agent in a chat waits. At a prompt, it goes by what the CLI reports, what is on its screen, and its notifications or bell, as detailed below.

## Start a chat

BeagleTerm hosts agents you bring: it ships no AI model, sells no access, and stores no provider sign-in. Install each CLI and sign in with your own account on the host where the session runs (see [BeagleTerm and coding-agent CLIs](../../../compare/agent-clis/)).

Chats show tool approvals as cards instead of terminal text. Typing `/` in the command bar lists every slash command. `/claude` runs the `claude` CLI, and `/acp` recognizes five built-in short names:

| Command | Agent | Runs |
| --- | --- | --- |
| `/acp copilot` | GitHub Copilot CLI | `copilot --acp --stdio` |
| `/acp agy` | Google Antigravity | `agy acp` |
| `/acp opencode` | opencode | `opencode acp` |
| `/acp codex` | Codex | `codex-acp` |
| `/acp cursor` | Cursor | `agent acp` |

For those five names, BeagleTerm adds the ACP flags and turns recognized bypass flags like `--yolo` into **Allow all**. Any other command after `/acp` (such as `/acp my-agent --serve`) runs as written with its arguments passed through, as long as it speaks ACP over standard input and output. Bare `/acp` runs `BEAGLE_ACP_COMMAND` when set. Otherwise it opens a picker with the project's last agent selected (or `opencode`) and starts nothing until you choose. There's no `/pilot` or `/copilot` command (use `/acp copilot`), and `/acp claude` tells you to use `/claude`.

Chats need a session server on their host: a local desktop, `/wsl` (a desktop on a WSL distro), or `/workspace user@host` (a desktop on a Linux x64 SSH host with a remote session server). `/ssh` and `/docker` open only a terminal with no remote session server, so they hold no chat.

On Linux and WSL, the session server reads your shell's `PATH` once on first use, so `~/.bashrc` entries count. A CLI added to an existing `PATH` folder works at once. A new folder needs a session-server restart, which ends the agents running in it. On Windows, the session server reads User and Machine `PATH` every time an agent starts.

A few CLIs need an extra step to install or sign in:

- Codex in a chat needs its adapter (`npm install -g @agentclientprotocol/codex-acp`); plain `codex` is for a shell prompt.
- Install GitHub Copilot CLI with `npm install -g @github/copilot`, `winget install GitHub.Copilot`, or `brew install --cask copilot-cli`, then run `copilot` once and sign in with `/login`.
- For other built-in `/acp` CLIs that are missing, the chat prints install and sign-in steps.
- If `claude` is missing, the chat says `Could not start Claude: ...` (check `claude --version` on that host). If you aren't signed in, it shows a **Sign in** button after the refusal, or you can run `claude` once and follow `/login`.

<!-- SCREENSHOT: coding-agent-chat.png | Claude Code chat panel open beside a terminal with a permission prompt visible and the dock card showing needs-input, 1440x900 -->

## Permission prompts and levels

When a `/claude` chat pauses for approval, BeagleTerm shows a **Permission Request** card with **Approve** and **Deny**, and can offer **Accept edits for this session** and **Always allow**. Cards appear only when Claude Code asks; harmless calls like reading files often run without one, depending on its settings and mode. A plan shows a **Claude has a plan** card with **Approve and accept edits**, **Approve and ask for each edit**, and **Change the plan…**. An `/acp` chat shows whichever options the agent sends.

Each `/acp` chat has a permission selector in its header: **Ask**, **Accept edits**, **BeagleTerm reviews**, and **Allow all**. **BeagleTerm reviews** allows requests that clearly only read, edit, build, or test inside the project and asks about the rest. It uses rules, not a model, and filters only what the agent asks. It isn't a sandbox, because agents can do some things without asking. Only you can choose **BeagleTerm reviews** or **Allow all**.

An agent's question, or a plan it wants to carry out, always waits for you, at every permission level. Below **Allow all**, BeagleTerm also sets up Codex and opencode so that they ask before they act; if an agent can't be set up that way, the chat's header says that it may not ask.

If you pair a phone over Tailscale (the only supported way), turning on **Agent chats** in **Settings > Remote access** lets you answer `/acp` permission requests there. Prompts from `/claude` can only be answered in the window. Pairing a phone approves nothing by itself. Without **Agent chats**, a paired phone only answers [Inbox](../../inbox/) (beta) cards and agent questions.

## See every file a chat changed

Click **Changes** in the header of a `/claude` or `/acp` chat to see every file the agent changed. All edits to a file appear as one diff against the file as it is now, so later changes and deletions show too. `Esc` closes the list, and it's the same after a reload.

The list holds only what the agent reported. Files changed by a shell command or another program aren't in it, and the list says how many commands the chat ran. If BeagleTerm can't work out one combined diff for a file (for example, because it was deleted or an edit can no longer be found in it), it says why and shows the edits one by one. Some `/acp` agents don't send diffs; the list then names only the files.

## What keeps running when you close the window

Closing or reloading the window, detaching a desktop (`Ctrl+W` from the command bar), or dropping a VPN link leaves agents running on the session server and replays their output on reattach. Detached desktops wait under **Closed here** in the left sidebar.

Clicking `×` on an open chat or terminal tile parks it on the dock, still running. Clicking `×` on its dock card ends it after asking to confirm. Clicking the card brings it back, and `Ctrl+Shift+D` docks the active terminal. Docked chats and terminals share the same [activity states](../../inbox/#the-five-states-and-their-order). Docking doesn't add anything to the [Inbox](../../inbox/) (beta); anything waiting for you—docked or not—appears there under **Needs you** with **Open the chat** or **Go to terminal**.

These actions end a running agent:

- Selecting **Shut down** (or `×`) on its dock card, which asks to confirm and names what will stop.
- Pressing `Ctrl+C` twice within 1.5 seconds in an idle chat with an empty input and nothing selected. During a turn, `Ctrl+C` stops the turn without ending the agent.
- Shutting down its desktop, stopping or restarting the session server, or rebooting the host.

On a live session-server upgrade, `/claude` chats keep running or resume while `/acp` chats stop, and BeagleTerm asks first. In the current Windows beta, an in-app update stops the local session server and ends local agents. See [Persistence](../persistence/) for the full breakdown.

## Resume after a session-server restart

When a stop, restart, or reboot ends an agent, its transcript stays on disk on the host that ran it. Reopening the desktop shows the chat read-only with one button:

- **Resume** continues in a new process when the provider supports it (Claude Code and ACP agents that support loading a session).
- **Start over** appears instead when there's nothing to resume. If a provider refuses to resume, BeagleTerm starts a new conversation too.

Older Copilot chats from `/pilot` reopen read-only with a button to start an `/acp copilot` chat.

## Agent CLIs started at a shell prompt

On Windows and Linux hosts, the session server inspects child processes below a shell (including under Node or Python) and recognizes `claude`, `codex`, `gemini`, `opencode`, `copilot`, `kimi`, `goose`, `aider`, `amp`, `crush`, `cursor-agent`, `qwen`, `agy`, `droid`, `pi`, `atomic`, and `kiro-cli`. A macOS client's local sessions rely on a CLI reporting its own state through hooks or `OSC 7501` (an escape sequence a program prints).

Every recognized CLI shows **Working** and **Ready** from how recently it wrote output. Hooks and `bctl` (BeagleTerm's command-line tool) call Ready `idle`. **Needs you** comes from one of three places:

- **The CLI's own report** (`OSC 7501` or a hook), which overrides the other two. Recent versions of most of these CLIs report by themselves: Claude Code, Codex CLI, Antigravity, Copilot CLI, opencode 2, Qwen Code, Goose, Crush, Kimi, Pi, Atomic, Factory Droid, Amp, and Kiro.
- **Its screen**: approval prompts of Claude Code, Codex CLI, Gemini CLI, and opencode.
- **Its desktop notification or bell**, when it doesn't report its state. This never counts as done.

Cursor CLI and Aider show only Working and Ready at a prompt, unless they send a notification or ring the bell.

To let a shell-prompt CLI report its state directly, install BeagleTerm's hooks with `bctl`. `bctl hooks install` keeps your existing settings and saves a `.beagle-bak-*` backup. These hooks don't work on native Windows because there's no `/dev/tty`. Claude Code on Windows uses the BeagleTerm plugin instead, whose hooks work there. Because Claude Code already reports its state through the plugin, you only need `bctl hooks install claude` if you turn the plugin off or run a version older than `2.1.280`.

```bash
bctl hooks print gemini              # inspect the config (claude, codex, or gemini)
bctl hooks install gemini --dry-run  # preview merged settings
bctl hooks install gemini            # merge into settings and save a .beagle-bak-* backup
```

You can also set a terminal's state by hand:

```bash
bctl activity report --state working # working, idle, or needs-input
```

The Codex hook only reports "turn complete", not approval prompts.

See [Telling BeagleTerm what your CLI is doing](../../../docs/guides/ai-cli-hooks/) for the hook and escape-sequence spec.

## The agent plugin

BeagleTerm ships the `beagleterm` plugin and `bctl mcp` (its Model Context Protocol server) so agents can work with BeagleTerm directly. Through them, an agent can read terminals, split panes, open browser panels, run work in the session server, message other agents, and post notices or question cards to your [Inbox](../../inbox/) (beta) and paired phone.

In `/claude` chats and BeagleTerm terminals, Claude Code `2.1.280` or later loads the plugin automatically with no install or config change. Turn it off in **Settings > Add-ons**, with `BEAGLE_AGENT_PLUGIN=off`, or with `"enabledPlugins": {"beagleterm@inline": false}` in Claude Code's settings. Claude Code outside BeagleTerm or older than `2.1.280` doesn't load the plugin by itself. The marketplace commands or `bctl plugin install` are the way to install it; see [Agent plugin and MCP server](../../agents/plugin/).

For `/acp` chats, the session server offers BeagleTerm's MCP server automatically. Turn it off in **Settings > Add-ons** or with `BEAGLE_AGENT_PLUGIN=off`. `enabledPlugins` is for Claude Code only. Because an `/acp` chat isn't in a terminal, terminal-only tools like panels return `no-identity`, while notices, questions, and messages work.

Codex, opencode, Copilot CLI, Qwen Code, goose, and Pi get BeagleTerm's tools or skills in its terminals with no setup. For Gemini CLI, Crush, Factory Droid, and Cursor CLI, a card asks once before BeagleTerm adds them to the agent's settings; see [what each agent can do](../../agents/plugin/#other-agents-in-a-terminal).

To use them outside BeagleTerm, run `bctl agents setup --agent <name>` once to add the MCP server to that CLI's config and copy 17 skills into `~/.agents/skills/`. Running that command a second time reports everything is current. Without `--agent`, `bctl agents setup` writes nothing and lists CLIs on `PATH`.

```bash
bctl agents setup                          # list CLIs on PATH without writing anything
bctl agents setup --agent codex --dry-run  # preview what would be written
bctl agents setup --agent codex            # also accepts opencode, gemini, copilot, qwen, crush, droid, cursor-agent, or all
bctl agents status                         # show what is configured
```

To remove the MCP configuration later, run:

```bash
bctl agents remove --agent codex
```

See [MCP tools](../../reference/mcp-tools/) and [Agents in BeagleTerm](../agents-in-beagleterm/) for tool and setup details. For scripts or hooks that drive the open window without MCP, a small set of `bctl` commands uses a local control socket; see [how bctl finds the server and the window](../../reference/bctl/#where-it-is-installed-and-how-it-finds-the-server) and [Environment variables](../../reference/environment/).
