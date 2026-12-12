---
title: BeagleTerm and coding-agent CLIs
description: BeagleTerm hosts Claude Code and ACP agents such as GitHub Copilot CLI. It does not replace them.
---

Claude Code, Codex CLI, and Gemini CLI are agents. BeagleTerm is the place they run. As of 2026-11-06 the sources list these versions.

| CLI | Notes from its own sources |
| --- | --- |
| Claude Code (2.1.319) | Needs an account. |
| Codex CLI (rust-v0.167.0) | Apache-2.0. |
| Gemini CLI (0.67.0) | The README says there is no free tier. Free access moved to "Antigravity CLI" on 2026-06-18. |

## What BeagleTerm adds around them

- **Chat windows** for Claude Code (`/claude`) and ACP agents (`/acp copilot` for GitHub Copilot CLI, `/acp agy` for Antigravity, `/acp opencode`, `/acp codex` for Codex, `/acp cursor` for Cursor CLI, or any other ACP agent).
- **Survival.** The chat is owned by the session server. Reloading the window does not stop the agent, and a daemon restart leaves a transcript you can resume.
- **Attention.** A permission prompt in any of the three CLIs, even in a docked terminal, becomes `needs-input` in the dock.
- **Remote execution.** `/claude` in an SSH tab runs the CLI on that host, next to the code.
- **Hooks.** `beaglectl hooks print` produces configuration that reports state to the dock, and `beaglectl hooks install` merges it into the CLI's settings.

## What it does not add

- No agent of its own and no model access. You bring the CLI and its account.
- No MCP server.
- Codex CLI and Gemini CLI run as terminal programs (with prompt detection), not in a dedicated chat window.
