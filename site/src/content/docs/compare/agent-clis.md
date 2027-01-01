---
title: BeagleTerm vs Claude Code, Codex CLI and Gemini CLI
description: "Compare BeagleTerm with Claude Code, Codex CLI, and Gemini CLI: persistent terminals and chats, remote Linux x64 sessions, hooks, and an MCP server using your own CLIs."
head:
  - tag: title
    content: BeagleTerm vs Claude Code, Codex CLI and Gemini CLI
---

BeagleTerm runs the coding CLIs you already use inside a desktop terminal rather than replacing them. A background **session server** owns your terminals and chats, so they keep running after you close the window. That works locally, or on WSL and Linux x64 SSH hosts when you type `/wsl` or `/workspace user@host` in the **command bar**, BeagleTerm's prompt at the bottom of each tab. You install each CLI where it runs and bring your own account.

Through its `bctl` tool, BeagleTerm adds status hooks, a Model Context Protocol (MCP) server via `bctl mcp`, and a beta Inbox for approvals. To try it, [install BeagleTerm](../../guide/install/) and enter `/x claude`, `/x codex`, or `/x gemini` in the command bar to open that CLI in its own **terminal tile**. Close the window while it works, then reopen BeagleTerm to return to the live session.

:::note[When to stick with your current terminal or the CLI's own app]
- You run one agent at a time in a terminal you already like, or inside tmux, and don't need a desktop Inbox (beta) or phone approvals.
- You only use Claude Code. Its [background sessions](https://code.claude.com/docs/en/agent-view.md) run without an open terminal via `claude agents` (a research preview). Its [desktop app](https://code.claude.com/docs/en/desktop.md) offers optional per-session git worktrees, a [Linux beta](https://code.claude.com/docs/en/desktop-linux.md), and Windows ARM64. [Remote Control](https://code.claude.com/docs/en/remote-control.md) gives paid plans phone hand-off without Tailscale.
- You want Codex in a first-party chat window. The [ChatGPT desktop app](https://learn.chatgpt.com/docs/app) includes [git worktrees](https://learn.chatgpt.com/docs/environments/git-worktrees), [SSH projects, and phone access](https://learn.chatgpt.com/docs/remote-connections).
- You work on macOS (an unsigned preview) or need persistent remote sessions on ARM Linux or macOS hosts; see [What BeagleTerm does not add](#what-beagleterm-does-not-add).
:::

## How each CLI runs in BeagleTerm

Run any CLI's own interface in a terminal tile, or open a BeagleTerm chat window from the command bar with `/claude` for Claude Code or `/acp` for Agent Client Protocol (ACP) CLIs. Bare `/acp` runs `BEAGLE_ACP_COMMAND` when set, or opens an agent picker and starts nothing until you choose. A CLI that runs at a shell prompt may not work with `/acp`, and **Resume** works only for agents that can reload a saved session.

| Agent | At a shell prompt | In a BeagleTerm chat window | Version (checked 2026-12-31) |
| --- | --- | --- | --- |
| Claude Code | `claude` | `/claude` | [`v2.1.358`](https://github.com/anthropics/claude-code/releases/tag/v2.1.358) |
| Codex CLI | `codex` | `/acp codex` (through [`codex-acp` `v2.18.0`](https://github.com/agentclientprotocol/codex-acp/releases/tag/v2.18.0)) | [`rust-v0.180.0`](https://github.com/openai/codex/releases/tag/rust-v0.180.0) |
| Gemini CLI | `gemini` | Not in the built-in picker; `/acp gemini` still launches it | [`v0.74.1`](https://github.com/google-gemini/gemini-cli/releases/tag/v0.74.1) |
| GitHub Copilot CLI | `copilot` | `/acp copilot` | [`v1.0.129`](https://github.com/github/copilot-cli/releases/tag/v1.0.129) |
| Antigravity | `agy` | `/acp agy` | [`1.6.7`](https://github.com/google-antigravity/antigravity-cli/releases/tag/1.6.7) |
| opencode | `opencode` | `/acp opencode` | [`v2.7.0`](https://github.com/anomalyco/opencode/releases/tag/v2.7.0) |
| Grok Build (merged Cursor and Grok CLIs) | `grok` or `agent` | `/acp cursor` | [`2.0.31`](https://x.ai/cli/changelogs/2.0.31.external.md); Cursor agent [`2026.12.29`](https://github.com/agentclientprotocol/registry/blob/main/cursor/agent.json) |

## Setup and limits by agent

### Claude Code

Claude Code requires a Pro, Max, Ultra, Team, Enterprise, or Console account, or a third-party provider ([Claude Code setup docs](https://code.claude.com/docs/en/setup.md)). Its [Remote Control](https://code.claude.com/docs/en/remote-control.md) needs a paid subscription and allows one session per interactive process, or 32 sessions by default in server mode. Pass an initial prompt with `/claude [prompt]`, and run `bctl hooks install claude` to report status to BeagleTerm. `/claude` needs `claude` on your `PATH`, not a shell alias or function; see [Background calls to your Claude account](#background-calls-to-your-claude-account) for default background usage.

### Codex CLI

Codex CLI is Apache-2.0 and needs a ChatGPT plan or API key ([Codex CLI README](https://github.com/openai/codex)). BeagleTerm recognizes its approval prompts in a terminal tile. For a `/acp codex` chat window, install [`codex-acp`](https://github.com/agentclientprotocol/codex-acp) with `npm install -g @agentclientprotocol/codex-acp`. Run `bctl agents setup --agent codex` to register MCP and skills, and `bctl hooks install codex` for status hooks.

### Gemini CLI

Gemini CLI is Apache-2.0, maintained for Gemini Code Assist licenses and legacy paid API or Vertex keys, and isn't tuned for Gemini 4 models ([Gemini CLI README](https://github.com/google-gemini/gemini-cli)). Free and Google AI Pro or Ultra accounts moved to Antigravity CLI on June 18, 2026 ([Google's transition announcement](https://developers.googleblog.com/an-important-update-transitioning-gemini-cli-to-antigravity-cli/)). Run `bctl agents setup --agent gemini` for MCP and skills, and `bctl hooks install gemini` for status hooks. `/acp gemini` passes `--experimental-acp`, which Gemini CLI deprecates in favor of `--acp` ([Gemini CLI ACP docs](https://github.com/google-gemini/gemini-cli/blob/main/docs/cli/acp-mode.md)); set `BEAGLE_ACP_COMMAND` to override bare `/acp`.

### GitHub Copilot CLI

GitHub Copilot CLI requires a Copilot subscription, and the [GitHub Copilot Free plan](https://github.com/features/copilot/plans) includes the CLI. Copilot CLI offers `/worktree`, remote control, and an [ACP server in public preview](https://docs.github.com/en/copilot/reference/copilot-cli-reference/acp-server). Run `bctl agents setup --agent copilot` for MCP and skills; `bctl hooks install` has no Copilot target.

### Antigravity

Antigravity uses Free, Google AI Pro, or Google AI Ultra accounts (per the [Gemini CLI README](https://github.com/google-gemini/gemini-cli)), offers `agy acp` and `agy remote-control`, and installs with its [install script](https://antigravity.google/cli/install.sh). `bctl agents setup` and `bctl hooks install` have no `agy` target.

### opencode

opencode is MIT-licensed and provides [`opencode acp`](https://opencode.ai/docs/acp/). Run `bctl agents setup --agent opencode` for MCP and skills; `bctl hooks install` has no `opencode` target.

### Grok Build

The Cursor CLI and Grok CLI merged into [Grok Build](https://docs.grok.com/build/whats-new). `/acp cursor` launches `agent acp`, whereas Grok Build documents [`grok agent stdio`](https://docs.grok.com/build/cli/headless-scripting) for ACP, so set `BEAGLE_ACP_COMMAND` to override bare `/acp` if `/acp cursor` doesn't connect. `bctl agents setup` and `bctl hooks install` have no target for it.

## What BeagleTerm adds around the CLIs

- **Persistence.** The session server owns every local, `/wsl`, and `/workspace` terminal and agent chat.
  - **Closing the window:** Everything keeps running.
  - **BeagleTerm's own in-app update on Windows:** In the current release, it stops the local session server, so local programs end. In the next beta, the server normally keeps running.
  - **Live upgrade:** When BeagleTerm connects to a host whose session server is older, it can hand the terminals to the new one while they run on Linux and Windows.
  - **Planned stop:** In both releases, shells reopen in their folders and chats that can resume open again. In the current release, builds, tests, and dev servers start again from the beginning. In the next beta, those builds, tests, and dev servers (not shells or chats) stay ended and offer **Run again**.
  - **Host reboot:** Only chats that can resume open again, and nothing is sent to them.

  See [Persistence](../../guide/features/persistence/) for transcripts, chat upgrades, and full restart details.
- **One Inbox (beta) and five states.** Every terminal and chat reports `disconnected`, `needs-input`, `stalled`, `working`, or `ready`. Approval prompts in Claude Code, Codex CLI, and Gemini CLI set `needs-input` and appear in the Inbox (beta). With [phone access](../../guide/features/phone-access/) over Tailscale and the optional `beagle-web` server, you can answer an agent's prompts with the default **Respond** permission. **Full terminal** is only for plain shells and PowerShell console prompts.
- **MCP server and agent plugin.** `bctl mcp` is an MCP server over standard input and output, and the `beagleterm` plugin adds skills for using it. With them, an agent can read and drive terminals, split panes, message other agents, show option cards and interviews, post notices, run long operations, and use stored secrets without seeing their values.
  - **Claude Code:** Run `claude mcp add beagleterm -- bctl mcp`, or `bctl agents setup --agent claude`. To stop BeagleTerm from injecting the plugin into Claude Code terminals, set `BEAGLE_AGENT_PLUGIN=off` in the session server's environment.
  - **Codex, opencode, and Copilot:** In the next beta, an agent started in a BeagleTerm terminal has the MCP tools without a setup, as Claude Code does. `bctl agents setup --agent <codex|opencode|copilot>` adds the skills, and is the way in the current release.
  - **Gemini:** In the next beta, BeagleTerm asks once whether it may add its tools to Gemini's settings. Or run `bctl agents setup --agent gemini`.
  - [What each agent gets](../../guide/agents/plugin/) lists the others.

  A session server keeps the environment it started with. Set variables with `setx` on Windows or `export` before launching on Linux, pick **Close all** in the `≡` menu (which ends local sessions), and reopen BeagleTerm. On SSH or WSL hosts, the server starts in a non-interactive shell, so `~/.bashrc` exports may not reach it.
- **Hooks.** Run `bctl hooks print` to inspect the hook configuration for `claude`, `codex`, or `gemini`. Run `bctl hooks install` to back up the CLI's settings and add hooks that report its state to the **dock**, the strip tracking each terminal. Add `--dry-run` to preview the change, or set a state by hand with `bctl activity report --state <state>`.
- **Remote execution.** Inside a `/wsl` or `/workspace user@host` tab, `/claude` and shell CLIs run on that Linux x64 host beside your code, with drag-and-drop uploads over the same connection. On SSH workspaces, BeagleTerm detects listening TCP ports other than port 22 and offers to forward them. Forwarded ports end with the window, and a port you forwarded by hand or marked **Always** is forwarded again when BeagleTerm detects it again.

  Raw `/ssh` and `/docker` run an ordinary client on the current host's session server. They survive closing the window, deploy no session server at the destination, can't host BeagleTerm agent chats there, and end when the client or session server stops.

### Background calls to your Claude account

By default, where `claude` is installed, BeagleTerm sends text from quiet agent terminals and from waiting `/claude` messages to Claude on your account, using some of its quota. See [Privacy](../../privacy/#background-claude-checks) for what gets sent and how to turn both checks off.

## What BeagleTerm does not add

- **No model, no API access, and no built-in agent.** You install each CLI where the session runs and bring your own account.
- **Platform and host limits.** Windows 11 x64 has a self-updating client, Linux x64 has no self-update, and macOS ships unsigned preview archives; see [Install BeagleTerm](../../guide/install/). `/workspace` and `/wsl` require a Linux x64 host. An ARM64 host is refused with "its processor (aarch64) cannot run the session server", though `/ssh user@host` still works there.
- **No built-in worktree review or PR flow.** BeagleTerm has no built-in review of a worktree's changes and no pull request flow. [Claude Code desktop](https://code.claude.com/docs/en/desktop.md) can give each session its own git worktree (off by default), plus diff review and PR monitoring. The [ChatGPT desktop app](https://learn.chatgpt.com/docs/environments/git-worktrees) adds worktrees for Codex. [Conductor `0.107.1`](https://www.conductor.build/changelog) from Meta gives each task a [branch, diff, and PR flow](https://www.conductor.build/docs/concepts/workflow) on Mac, iOS, and [Conductor Cloud](https://www.conductor.build/). [Claude Squad `v1.0.20`](https://github.com/smtg-ai/claude-squad/releases/tag/v1.0.20) runs each task in its own [tmux session and worktree](https://github.com/smtg-ai/claude-squad), so it keeps going after detach (both checked `2026-12-31`).
- **Tailscale required for phone access.** Answering agents from a phone uses the optional `beagle-web` server on `127.0.0.1` over your Tailscale tailnet via `tailscale serve`. The project runs no relay server.

## Related pages

- [How BeagleTerm compares](../): overview of all comparisons.
- [Coding agents in BeagleTerm](../../guide/features/coding-agents/): `/claude`, `/acp`, hooks, and plugin setup.
- [Agents in BeagleTerm](../../guide/features/agents-in-beagleterm/): option cards, interviews, notices, surfaces, and mailboxes.
- [Background tasks and the dock](../../guide/features/background-and-dock/): activity states, `bctl op`, and `bctl term`.
- [Persistence](../../guide/features/persistence/): what survives closes, live upgrades, restarts, and reboots.
- [Phone access](../../guide/features/phone-access/): setting up `beagle-web` over Tailscale.
- [BeagleTerm limitations](../../guide/reference/limitations/): full list of current limits.
- [Install BeagleTerm](../../guide/install/): packages, prerequisites, and install steps.

If a CLI version or fact on this page is out of date, use **Edit this page** or open an issue on [GitHub](https://github.com/standardbeagle/beagle-term/issues).
