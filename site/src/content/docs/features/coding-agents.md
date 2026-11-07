---
title: Coding agents
description: Claude Code, GitHub Copilot, and ACP agents run as chats owned by the session server.
---

After this page you can start each kind of agent chat, and you know what survives a reload.

## Start a chat

| Command | Agent |
| --- | --- |
| `/claude [prompt]` | Claude Code CLI, driven over its streaming JSON protocol. |
| `/pilot [prompt]` | GitHub Copilot through the Copilot SDK. |
| `/acp [agent]` | Any Agent Client Protocol agent: opencode, gemini (`--experimental-acp`), goose. Bare `/acp` uses `BEAGLE_ACP_COMMAND`, else opencode. |

The agent CLI must be installed on the machine that runs the session. In a remote tab, `/claude` runs the CLI on that host. The daemon's `PATH` is not your interactive `PATH`, so a CLI installed only through `~/.bashrc` may not be found.

All three share one chat window with permission prompts, and the same activity ring and attention behaviour as terminals.

## What the daemon owns

The chat runs in the session server, not in the window. A reload or disconnect detaches it; the agent keeps running and its output is buffered and replayed on reattach. After a daemon restart the chat reopens read-only with its transcript and a Resume button. See [Persistence](/features/persistence/).

A permission prompt on a docked terminal shows as `needs-input` in the dock, so you can answer it from another desktop.

## Hooks for other agent CLIs

`beaglectl hooks print claude`, `codex`, or `gemini` prints a hook configuration that reports working, needs-input, and idle to the dock. `beaglectl hooks install claude`, `codex`, or `gemini` merges it into that CLI's settings, keeps what is already there, and saves a backup first; add `--dry-run` to preview. `beaglectl activity report --state <state>` sets a state by hand.

## Scripting the app

The app exposes a local JSON-RPC control socket (`BEAGLE_CONTROL_SOCKET`, with `BEAGLE_CONTROL_KEY`) that `beaglectl exec`, `beaglectl list`, and `beaglectl status` use. No MCP server ships with BeagleTerm.
