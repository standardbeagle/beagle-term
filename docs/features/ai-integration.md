---
id: ai-integration
title: AI Integration
sidebar_label: AI Integration
sidebar_position: 5
---

# AI Integration

BeagleTerm opens AI agents as chat panels beside your terminals. There are three agent
commands (`/claude`, `/pilot`, `/acp`) and a handful of one-shot text commands
(`/summarize`, `/explain`, ...). Type `/` in the command input to see everything that is
available; the list shown there is generated from the same registry the commands dispatch from.

## Agent chats

| Command | Opens | Backed by |
|---------|-------|-----------|
| `/claude [prompt]` | Claude chat | The `claude` CLI, run on a PTY/pipe process |
| `/pilot [prompt]` | Copilot chat | The GitHub Copilot SDK (`copilot` CLI) |
| `/acp [agent [args]]` | ACP agent chat | Any Agent Client Protocol agent CLI |

Text after the command becomes the first prompt (`/claude Review my script`). There are no
aliases (`/c`, `/cp`) and no `/copilot` command: the Copilot chat is `/pilot`.

### Claude (`/claude`)

```powershell
/claude
/claude "Review my PowerShell script for best practices"
```

BeagleTerm runs the Claude CLI and renders its JSON stream as a chat. The CLI must be installed
and on the PATH of the machine the session runs on. In a WSL or SSH workspace the CLI runs on
that host, not on the Windows GUI machine.

### Copilot (`/pilot`)

```powershell
/pilot
/pilot "How do I filter an array in PowerShell?"
```

Uses the GitHub Copilot SDK and the Copilot CLI's own sign-in; there is no API key or model
setting in BeagleTerm. Set `BEAGLE_COPILOT_PATH` to point at a specific `copilot` binary.
Tool calls and reasoning are shown in the chat as they happen.

### ACP agents (`/acp`)

```powershell
/acp opencode
/acp gemini
```

Everything after `/acp` is the agent CLI to attach to. BeagleTerm adds the agent's ACP
activation flags for known agents (for example `opencode` runs `opencode acp`) and passes any
flags you type verbatim. A bare `/acp` uses the `BEAGLE_ACP_COMMAND` environment variable, then
the default agent (opencode).

### Sessions survive the GUI

Agent chats live in the session server, not in the window. Reloading the GUI or losing a VPN
link detaches a chat rather than ending it, and a running agent keeps working. When you reconnect,
the chat reattaches with its transcript replayed. If the session server itself restarted, the
chat reopens read-only over the recorded conversation, with a Restart button that resumes the
provider's session where it can. Closing the chat (the close button, not a reload) is what ends
the agent.

## Text commands

These send the text after the command to an AI backend with a task-specific system prompt and
stream the answer inline.

| Command | Description |
|---------|-------------|
| `/summarize` | Summarize text |
| `/explain` | Explain code, errors, or technical concepts |
| `/fix` | Suggest fixes for errors or broken code |
| `/translate` | Translate between programming or natural languages |
| `/rewrite` | Rewrite or refactor code and text |
| `/extract` | Extract structured data from text, logs, or JSON |

## Configuration

Agent behaviour is configured with environment variables, not a config file:

| Variable | Effect |
|----------|--------|
| `BEAGLE_ACP_COMMAND` | Agent CLI used by a bare `/acp` |
| `BEAGLE_COPILOT_PATH` | Path to the `copilot` binary used by `/pilot` |

## Troubleshooting

**Claude does not start.** Check that the CLI is installed where the session runs:

```powershell
claude --version
```

**Copilot will not authenticate.** Sign in with the Copilot CLI itself; BeagleTerm uses its
credentials.

**Unknown command.** A slash-shaped word that no command claims is reported as unknown with
suggestions (`/copilot` suggests `/pilot`).