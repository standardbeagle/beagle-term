---
title: BeagleTerm vs Claude Code, Codex CLI and Gemini CLI
description: "See what BeagleTerm adds around Claude Code, Codex CLI and Gemini CLI: chats that survive, one Inbox, remote runs and an MCP server. It is a host, not an agent."
head:
  - tag: title
    content: BeagleTerm vs Claude Code, Codex CLI and Gemini CLI compared
---

Claude Code, Codex CLI, and Gemini CLI are coding agents. BeagleTerm is the terminal host where they run, not a replacement for them. It has no model or account of its own. It keeps your agents running after you close the window, runs them on WSL and SSH hosts, gathers approvals and questions in one Inbox, and provides an MCP server (`beaglectl mcp`) that lets agents drive the terminal.

:::note[Run the CLI in your current terminal or its own app instead if...]
- You run one agent at a time in a terminal you already like (or inside tmux) and do not need a desktop Inbox or phone approvals.
- You use Claude Code desktop with Anthropic's Remote Control on a paid plan and want first-party git worktrees per session or phone hand-off without Tailscale (`2026-12-12`).
- You work on macOS (BeagleTerm on macOS is an untested preview with no archive in the current beta) or run agents on ARM Linux or macOS remote hosts.
- You expect a dedicated chat UI for Codex CLI or Gemini CLI. In BeagleTerm they run in a terminal tile (Gemini can also use `/acp`).
:::

**Last verified:** `2026-11-06` (Claude Code `2.1.319`, Codex CLI `rust-v0.167.0`, Gemini CLI `0.67.0` from each project's documentation and releases) and `2026-12-12` (Claude Code desktop redesign `2026-04-14` and Remote Control `February 2026`, paid plans, one remote session per instance). Re-checked quarterly. <!-- NEEDS SOURCE: upstream documentation URLs and refreshed versions for Claude Code, Codex CLI, and Gemini CLI; re-verify Gemini CLI free-tier / Antigravity CLI note from 2026-06-18 -->

## How each CLI runs in BeagleTerm

BeagleTerm's own limits for each CLI are in the same table.

| CLI | Notes from its own sources | How BeagleTerm hosts it | BeagleTerm limits here |
| --- | --- | --- | --- |
| Claude Code (`2.1.319`) | Needs an account (`2026-11-06`). Desktop app redesigned `2026-04-14`; Remote Control (`February 2026`) supports one remote session per instance on paid plans (`2026-12-12`). | Dedicated chat (`/claude [prompt]`, streaming JSON) or at any shell prompt. Auto-loads the `beagleterm` plugin inside BeagleTerm terminals (`CLAUDE_CODE_PLUGIN_DIRS`, writes no config). Agent teams spawn teammates as visible tiles through built-in tmux commands. Hooks via `beaglectl hooks install claude`. | No model or account included. The daemon starts non-interactively and takes `PATH` from your shell's rc files (Unix) or User/Machine `PATH` (Windows); a shell alias or function is not a program it can start. Local Windows daemon restarts on app update (transcripts stay and chat offers **Resume**). |
| Codex CLI (`rust-v0.167.0`) | Apache-2.0 (`2026-11-06`). | Runs in a persistent terminal tile with automatic process and permission-prompt detection (`needs-input`). Register the MCP server and skills with `beaglectl agents setup --agent codex`; install hooks with `beaglectl hooks install codex`. | Runs as a terminal program, not in a dedicated chat window. No model or account included. |
| Gemini CLI (`0.67.0`) | README says there is no free tier; free access moved to "Antigravity CLI" on `2026-06-18` (`2026-11-06`). | Runs in a persistent terminal tile with process and permission-prompt detection, or in the chat window via `/acp` (`gemini --experimental-acp`). Register MCP and skills with `beaglectl agents setup --agent gemini`; install hooks with `beaglectl hooks install gemini`. | Terminal mode has no dedicated chat window; `/acp` relies on Gemini's `--experimental-acp` flag. No model or account included. |
| GitHub Copilot & ACP agents (`opencode`, `goose`, others) | Third-party CLIs and accounts you install yourself. | `/pilot [prompt]` for GitHub Copilot (Copilot SDK); `/acp [agent]` for ACP agents (bare `/acp` uses `BEAGLE_ACP_COMMAND`, else `opencode`). Process detection also recognises `opencode`, `copilot`, `kimi`, `goose`, `aider`, `amp`, `crush`, `cursor-agent`, `qwen`, and `agy`. Register MCP and skills with `beaglectl agents setup --agent opencode\|copilot\|all`. | Chat **Resume** continues a provider's conversation only where the provider supports it (Claude Code, Copilot, and ACP agents advertising `loadSession`); otherwise it starts fresh. Process detection reads the process list on Windows and Linux; on a macOS client's local sessions it falls back to self-reports. |

## What BeagleTerm adds around Claude Code, Codex CLI, and Gemini CLI

- **Persistence.** The session server, not the window, owns every terminal and agent chat. Closing or reloading the window detaches them; on reattach a terminal repaints its current screen and a chat replays its transcript. After a daemon restart, chats reopen read-only with their transcript, and **Resume** continues the conversation where the provider supports it. Transcripts are never deleted by age (the live file caps at 8 MB and moves older lines to `.archive`).
- **One Inbox and five states.** Every terminal and chat reports `disconnected`, `needs-input`, `stalled`, `working`, or `ready`. Permission prompts in Claude Code, Codex CLI, and Gemini CLI mark the terminal `needs-input`, light the desktop tab, raise a system notification when you are elsewhere, and show up in the Inbox. With the optional `beagle-web` host, you can also answer them on your phone over your own Tailscale tailnet.
- **MCP server and agent plugin (15 skills).** `beaglectl mcp` is an MCP server over standard input and output (`claude mcp add beagleterm -- beaglectl mcp`). Together with the `beagleterm` plugin's 15 skills, an agent can list, read, and drive terminals, split panes, message other agents through mailboxes, post option cards, interviews, notices, and surfaces, run long operations, and use stored secrets without seeing their values. Set `BEAGLE_AGENT_PLUGIN=off` to disable automatic loading in BeagleTerm terminals.
- **Hooks.** `beaglectl hooks print` and `beaglectl hooks install` (for `claude`, `codex`, or `gemini`) give each CLI hooks that report its state directly to the dock. `install` supports `--dry-run` and backs up existing settings first. `beaglectl activity report --state <state>` sets a state by hand.
- **Remote execution.** Running `/claude` or a shell CLI inside a `/wsl` or `/workspace user@host` tab runs the CLI on that Linux x64 host next to the code, with drag-and-drop file upload and, on SSH workspaces, automatic TCP port forwarding.

## What BeagleTerm does not add

- **No model, no API access, and no built-in agent.** You install each CLI on the machine that runs the session and bring your own account.
- **Platform and host limits.** Clients ship for Windows 11 x64 (self-updating installer, not Authenticode-signed yet) and Linux x64 (archive, no self-update); macOS is an untested preview with no archive in the current beta. Remote hosts must be Linux x64.
- **No first-party worktree or PR review flow.** Unlike Claude Code desktop, Conductor, or Claude Squad, BeagleTerm does not manage a git worktree per agent session for you.
- **Tailscale required for phone access.** Answering agents from a phone uses the optional `beagle-web` host over your Tailscale tailnet, not a hosted relay.

## Related pages

- [How BeagleTerm compares](../): overview of all comparisons.
- [Coding agents](../../guide/features/coding-agents/): `/claude`, `/pilot`, `/acp`, hooks, and plugin setup.
- [Agents in BeagleTerm](../../guide/features/agents-in-beagleterm/): option cards, interviews, notices, surfaces, and mailboxes.
- [Background tasks and the dock](../../guide/features/background-and-dock/): activity states, `beaglectl op`, and `beaglectl term`.
- [Phone access](../../guide/features/phone-access/): setting up `beagle-web` over Tailscale.
- [Limitations](../../guide/reference/limitations/): full list of current limits.
- [Install](../../guide/install/): Windows installer, portable zip, and Linux archive.

If a CLI version or fact on this page is out of date, use **Edit this page** below. <!-- NEEDS SOURCE: comparison-correction GitHub issue template URL -->
