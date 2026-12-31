---
title: BeagleTerm vs Claude Code, Codex CLI and Gemini CLI
description: "See what BeagleTerm adds around Claude Code, Codex CLI and Gemini CLI: chats that survive, one Inbox, remote runs and an MCP server. Bring your own CLI."
head:
  - tag: title
    content: BeagleTerm vs Claude Code, Codex CLI and Gemini CLI
---

BeagleTerm keeps Claude Code, Codex CLI, and Gemini CLI running after you close the window, locally or on a Linux x64 host through `/wsl` or `/workspace user@host`. Raw `/ssh` and `/docker` commands run ordinary clients on the current tab's host. They survive window close, but deploy no session server at the destination and cannot host BeagleTerm agent chats there. They end when the client exits or its session server stops. You install each CLI on the machine where it runs and bring your own account; BeagleTerm supplies the terminal and session server, not the model. It collects their approvals and questions in one Inbox, and lets agents drive the terminal through an MCP server (`bctl mcp`).

:::note[Run the CLI in your current terminal or its own app instead if...]
- You run one agent at a time in a terminal you already like (or inside tmux) and do not need a desktop Inbox or phone approvals.
- You use Claude Code desktop with Anthropic's Remote Control on a paid plan and want first-party git worktrees per session or phone hand-off without Tailscale (`2026-12-12`).
- You work on macOS (BeagleTerm on macOS is an untested, unsigned preview) or run agents on ARM Linux or macOS remote hosts.
- You want Codex in a chat window rather than a terminal. In BeagleTerm, Codex's chat window is `/acp codex`, through the `codex-acp` adapter; the `codex` CLI itself runs in a terminal tile.
:::

**Last verified** (re-checked quarterly):

- **Checked `2026-11-06`:** Claude Code `2.1.319`, Codex CLI `rust-v0.167.0`, and Gemini CLI `0.67.0`, from each project's documentation and releases.
- **Checked `2026-12-12`:** the Claude Code desktop redesign (2026-04-14) and Remote Control (launched February 2026: paid plans, one remote session per instance).

<!-- NEEDS SOURCE: upstream documentation URLs and refreshed versions for Claude Code, Codex CLI, and Gemini CLI; re-verify Gemini CLI free-tier / Antigravity CLI note from 2026-06-18 -->

## How each CLI runs in BeagleTerm

| Agent | At a shell prompt | In a BeagleTerm chat window |
| --- | --- | --- |
| Claude Code | `claude` | `/claude` |
| Codex CLI | `codex` | `/acp codex` (through `codex-acp`) |
| Gemini CLI | `gemini` | Terminal only (end-of-life; Antigravity's `/acp agy` replaces it) |
| GitHub Copilot CLI | `copilot` | `/acp copilot` |
| Antigravity | `agy` | `/acp agy` |
| opencode | `opencode` | `/acp opencode` |
| Cursor CLI | `agent` | `/acp cursor` |

### Setup and limits by agent

| CLI | Upstream facts | Setup in BeagleTerm | BeagleTerm limits |
| --- | --- | --- | --- |
| Claude Code (`2.1.319`) | Needs an account (`2026-11-06`). Remote Control: paid plans, one remote session per instance (`2026-12-12`). | `/claude [prompt]`, or `claude` in a tile (the plugin loads automatically). Hooks: `bctl hooks install claude`. | `/claude` needs `claude` on the `PATH`, not an alias or function. A session server restart, Windows update, or Linux live upgrade stops the chat; **Resume** continues it. |
| Codex CLI (`rust-v0.167.0`) | Apache-2.0 (`2026-11-06`). | `codex` in a tile (prompts detected). MCP and skills: `bctl agents setup --agent codex`. Hooks: `bctl hooks install codex`. | The chat window needs the `codex-acp` adapter (`npm install -g @agentclientprotocol/codex-acp`). |
| Gemini CLI (`0.67.0`) | Check Google's current access requirements and pricing before installing. <!-- VERIFY: Gemini CLI free-tier and Antigravity CLI claim against the upstream README --> | `gemini` in a tile. MCP and skills: `bctl agents setup --agent gemini`. Hooks: `bctl hooks install gemini`. | No longer offered as a built-in `/acp` agent; your own `/acp gemini` still launches it with `--experimental-acp`. |
| ACP agents (`copilot`, `agy`, `opencode`, `cursor`, others) | You install the CLI and provide any account it needs. | `/acp [agent]`. Bare `/acp` runs `BEAGLE_ACP_COMMAND` when set. Otherwise it opens an agent picker with this project's last agent preselected (else `opencode`); nothing starts until you choose. MCP and skills: `bctl agents setup --agent opencode` (or `copilot`, or `all`). | **Resume** only where the provider supports it (ACP agents advertising `loadSession`). A CLI detected at a prompt may not work with `/acp`. |

## What BeagleTerm adds around the CLIs

- **Persistence.** The session server, not the window, owns every local, `/wsl`, and `/workspace` terminal and agent chat (raw `/ssh` and `/docker` commands run ordinary clients on the current tab's host; they survive window close, but deploy no session server at the destination, cannot host agent chats there, and end when the client exits or its session server stops). Closing or reloading the window detaches them; on reattach a terminal repaints its current screen and a chat replays its transcript. After a session server restart, chats reopen read-only with their transcript, and **Resume** continues the conversation where the provider supports it. Transcripts are never deleted by age or size (the live file caps at 8 MB and moves older lines to `.archive`).
- **One Inbox and five states.** Every terminal and chat reports `disconnected`, `needs-input`, `stalled`, `working`, or `ready`. Permission prompts in Claude Code, Codex CLI, and Gemini CLI mark the terminal `needs-input`, light the desktop tab, raise a system notification when you are elsewhere, and show up in the Inbox. With the optional `beagle-web` host, you can also answer them on your phone over your own Tailscale tailnet; answering a terminal prompt needs the phone's **Full terminal** permission.
- **MCP server and agent plugin.** `bctl mcp` is an MCP server over standard input and output, and the `beagleterm` plugin adds skills for using it. With them an agent can read and drive terminals, split panes, message other agents, ask you questions through option cards and interviews, post notices, run long operations, and use stored secrets without seeing their values. To set them up:
  - **Claude Code in a BeagleTerm terminal:** the plugin and MCP server load automatically. Set `BEAGLE_AGENT_PLUGIN=off` to stop that.
  - **Claude Code elsewhere:** run `claude mcp add beagleterm -- bctl mcp`.
  - **Codex, Gemini, OpenCode, and Copilot:** run `bctl agents setup --agent <codex|gemini|opencode|copilot>`, inside BeagleTerm or not.
- **Hooks.** `bctl hooks print` and `bctl hooks install` (for `claude`, `codex`, or `gemini`) give each CLI hooks that report its state directly to the dock. `install` supports `--dry-run` and backs up existing settings first. `bctl activity report --state <state>` sets a state by hand.
- **Remote execution.** Running `/claude` or a shell CLI inside a `/wsl` or `/workspace user@host` tab runs the CLI on that Linux x64 host next to the code, with drag-and-drop file upload and, on SSH workspaces, detection of listening TCP ports with an offer to forward them.

## What BeagleTerm does not add

- **No model, no API access, and no built-in agent.** You install each CLI on the machine that runs the session and bring your own account.
- **Platform and host limits.** Clients ship for Windows 11 x64 (self-updating installer, not Authenticode-signed yet) and Linux x64 (self-contained archive, no self-update); macOS is an unsigned, untested preview with archives in the current beta. Remote hosts must be Linux x64.
- **No built-in worktree or PR review flow.** Claude Code desktop, Conductor, and Claude Squad manage a git worktree per agent session (`2026-12-12`); BeagleTerm does not.
- **Tailscale required for phone access.** Answering agents from a phone uses the optional `beagle-web` host over your Tailscale tailnet, not a hosted relay.

## Related pages

- [How BeagleTerm compares](../): overview of all comparisons.
- [Coding agents in BeagleTerm](../../guide/features/coding-agents/): `/claude`, `/acp`, hooks, and plugin setup.
- [Agents in BeagleTerm](../../guide/features/agents-in-beagleterm/): option cards, interviews, notices, surfaces, and mailboxes.
- [Background tasks and the dock](../../guide/features/background-and-dock/): activity states, `bctl op`, and `bctl term`.
- [Phone access](../../guide/features/phone-access/): setting up `beagle-web` over Tailscale.
- [BeagleTerm limitations](../../guide/reference/limitations/): full list of current limits.
- [Install BeagleTerm](../../guide/install/): Windows installer, portable zip, and Linux archive.

If a CLI version or fact on this page is out of date, use **Edit this page** below. <!-- NEEDS SOURCE: comparison-correction GitHub issue template URL -->
