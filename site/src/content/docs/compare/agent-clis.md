---
title: BeagleTerm vs Claude Code, Codex CLI and Gemini CLI
description: "See what BeagleTerm adds around Claude Code, Codex CLI and Gemini CLI: chats that survive, one Inbox, remote runs and an MCP server. Bring your own CLI."
head:
  - tag: title
    content: BeagleTerm vs Claude Code, Codex CLI and Gemini CLI
---

BeagleTerm keeps Claude Code, Codex CLI, and Gemini CLI running after you close the window. You install each CLI on the machine where it runs and bring your own account; BeagleTerm supplies the terminal and session server, not the model. BeagleTerm runs them locally or on a Linux x64 WSL or SSH host, collects their approvals and questions in one Inbox, and lets agents drive the terminal through an MCP server (`beaglectl mcp`).

:::note[Run the CLI in your current terminal or its own app instead if...]
- You run one agent at a time in a terminal you already like (or inside tmux) and do not need a desktop Inbox or phone approvals.
- You use Claude Code desktop with Anthropic's Remote Control on a paid plan and want first-party git worktrees per session or phone hand-off without Tailscale (`2026-12-12`).
- You work on macOS (BeagleTerm on macOS is an untested preview with no archive in the current beta) or run agents on ARM Linux or macOS remote hosts.
- You want Codex in a chat window rather than a terminal. In BeagleTerm, Codex CLI runs only in a terminal tile (Gemini CLI can also use the chat window through `/acp`).
:::

**Last verified** (re-checked quarterly):

- **Checked `2026-11-06`:** Claude Code `2.1.319`, Codex CLI `rust-v0.167.0`, and Gemini CLI `0.67.0`, from each project's documentation and releases.
- **Checked `2026-12-12`:** the Claude Code desktop redesign (2026-04-14) and Remote Control (launched February 2026: paid plans, one remote session per instance).

<!-- NEEDS SOURCE: upstream documentation URLs and refreshed versions for Claude Code, Codex CLI, and Gemini CLI; re-verify Gemini CLI free-tier / Antigravity CLI note from 2026-06-18 -->

## How each CLI runs in BeagleTerm

| Agent | At a shell prompt | In a BeagleTerm chat window |
| --- | --- | --- |
| Claude Code | `claude` | `/claude` |
| Codex CLI | `codex` | Terminal only |
| Gemini CLI | `gemini` | `/acp gemini` |
| GitHub Copilot | `copilot` | `/pilot` |

### Setup and limits by agent

| CLI | Notes from its own sources | How BeagleTerm hosts it | BeagleTerm limits here |
| --- | --- | --- | --- |
| Claude Code (`2.1.319`) | Needs an account (`2026-11-06`). Desktop app redesigned 2026-04-14; Remote Control (launched February 2026) allows one remote session per instance on paid plans (`2026-12-12`). | Open a chat with `/claude [prompt]` or run `claude` in a terminal tile. When you run `claude` in a BeagleTerm terminal, the `beagleterm` plugin loads automatically without changing your configuration. Agent teams open teammates as tiles. Optional hooks: `beaglectl hooks install claude`. | `/claude` finds `claude` on the `PATH` from your shell's rc files (Unix) or the User and Machine `PATH` (Windows), so a `claude` that exists only as a shell alias or function will not start. A session server restart, a Windows app update, or a Linux live server upgrade stops the chat. The transcript stays, and **Resume** continues the conversation. |
| Codex CLI (`rust-v0.167.0`) | Apache-2.0 (`2026-11-06`). | Runs in a persistent terminal tile with automatic process and permission-prompt detection (`needs-input`). Register the MCP server and skills with `beaglectl agents setup --agent codex`; install hooks with `beaglectl hooks install codex`. | Runs as a terminal program, not in a dedicated chat window. |
| Gemini CLI (`0.67.0`) | Check Google's current access requirements and pricing before installing. <!-- VERIFY: Gemini CLI free-tier and Antigravity CLI claim against the upstream README --> | Runs in a persistent terminal tile with process and permission-prompt detection, or in the chat window via `/acp gemini` (which runs `gemini --experimental-acp`). Register MCP and skills with `beaglectl agents setup --agent gemini`; install hooks with `beaglectl hooks install gemini`. | Terminal mode has no dedicated chat window; `/acp` relies on Gemini's `--experimental-acp` flag. |
| GitHub Copilot and ACP agents (`opencode`, `goose`, others) | Third-party CLIs and accounts you install yourself. | `/pilot [prompt]` (Copilot SDK) and `/acp [agent]` (bare `/acp` uses `BEAGLE_ACP_COMMAND`, else `opencode`). At a shell prompt BeagleTerm also detects `opencode`, `copilot`, `kimi`, `goose`, `aider`, `amp`, `crush`, `cursor-agent`, `qwen`, and `agy`; detection alone does not mean a CLI works with `/acp`. Setup: `beaglectl agents setup --agent opencode` (or `copilot`, or `all`). | **Resume** continues a chat only where the provider supports it (Claude Code, Copilot, ACP agents advertising `loadSession`); otherwise **Start over**. |

## What BeagleTerm adds around the CLIs

- **Persistence.** The session server, not the window, owns every terminal and agent chat. Closing or reloading the window detaches them; on reattach a terminal repaints its current screen and a chat replays its transcript. After a daemon restart, chats reopen read-only with their transcript, and **Resume** continues the conversation where the provider supports it. Transcripts are never deleted by age or size (the live file caps at 8 MB and moves older lines to `.archive`).
- **One Inbox and five states.** Every terminal and chat reports `disconnected`, `needs-input`, `stalled`, `working`, or `ready`. Permission prompts in Claude Code, Codex CLI, and Gemini CLI mark the terminal `needs-input`, light the desktop tab, raise a system notification when you are elsewhere, and show up in the Inbox. With the optional `beagle-web` host, you can also answer them on your phone over your own Tailscale tailnet.
- **MCP server and agent plugin (15 skills).** `beaglectl mcp` is an MCP server over standard input and output, and the `beagleterm` plugin adds 15 skills. With them an agent can read and drive terminals, split panes, message other agents, ask you questions through option cards and interviews, post notices, run long operations, and use stored secrets without seeing their values. To set them up:
  - **Claude Code in a BeagleTerm terminal:** the plugin and MCP server load automatically. Set `BEAGLE_AGENT_PLUGIN=off` to stop that.
  - **Claude Code elsewhere:** run `claude mcp add beagleterm -- beaglectl mcp`.
  - **Codex, Gemini, OpenCode, and Copilot:** run `beaglectl agents setup`, inside BeagleTerm or not.
- **Hooks.** `beaglectl hooks print` and `beaglectl hooks install` (for `claude`, `codex`, or `gemini`) give each CLI hooks that report its state directly to the dock. `install` supports `--dry-run` and backs up existing settings first. `beaglectl activity report --state <state>` sets a state by hand.
- **Remote execution.** Running `/claude` or a shell CLI inside a `/wsl` or `/workspace user@host` tab runs the CLI on that Linux x64 host next to the code, with drag-and-drop file upload and, on SSH workspaces, detection of listening TCP ports with an offer to forward them.

## What BeagleTerm does not add

- **No model, no API access, and no built-in agent.** You install each CLI on the machine that runs the session and bring your own account.
- **Platform and host limits.** Clients ship for Windows 11 x64 (self-updating installer, not Authenticode-signed yet) and Linux x64 (archive, no self-update); macOS is an untested preview with no archive in the current beta. Remote hosts must be Linux x64.
- **No built-in worktree or PR review flow.** Claude Code desktop, Conductor, and Claude Squad manage a git worktree per agent session (`2026-12-12`); BeagleTerm does not.
- **Tailscale required for phone access.** Answering agents from a phone uses the optional `beagle-web` host over your Tailscale tailnet, not a hosted relay.

## Related pages

- [How BeagleTerm compares](../): overview of all comparisons.
- [Coding agents in BeagleTerm](../../guide/features/coding-agents/): `/claude`, `/pilot`, `/acp`, hooks, and plugin setup.
- [Agents in BeagleTerm](../../guide/features/agents-in-beagleterm/): option cards, interviews, notices, surfaces, and mailboxes.
- [Background tasks and the dock](../../guide/features/background-and-dock/): activity states, `beaglectl op`, and `beaglectl term`.
- [Phone access](../../guide/features/phone-access/): setting up `beagle-web` over Tailscale.
- [BeagleTerm limitations](../../guide/reference/limitations/): full list of current limits.
- [Install BeagleTerm](../../guide/install/): Windows installer, portable zip, and Linux archive.

If a CLI version or fact on this page is out of date, use **Edit this page** below. <!-- NEEDS SOURCE: comparison-correction GitHub issue template URL -->
