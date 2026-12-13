---
id: ai-integration
title: AI Integration
sidebar_label: AI Integration
sidebar_position: 5
---

# AI Integration

BeagleTerm opens AI agents as chat panels beside your terminals. There are two agent
commands: `/claude` and `/acp <agent>` (GitHub Copilot CLI, Antigravity, opencode, or any other
ACP agent). Type `/` in the command input to see everything that is available; the list shown
there is generated from the same registry the commands dispatch from.

## Agent chats

| Command | Opens | Backed by |
|---------|-------|-----------|
| `/claude [prompt]` | Claude chat | The `claude` CLI, run on a PTY/pipe process |
| `/acp [agent [args]]` | ACP agent chat | An Agent Client Protocol agent CLI (`copilot`, `agy`, `opencode`, `codex`, `cursor`, or any other) |

Text after `/claude` becomes the first prompt (`/claude Review my script`). There are no
aliases (`/c`, `/cp`) and no `/pilot` or `/copilot` command: GitHub Copilot is `/acp copilot`.

### Claude (`/claude`)

```powershell
/claude
/claude "Review my PowerShell script for best practices"
```

BeagleTerm runs the Claude CLI and renders its JSON stream as a chat. The CLI must be installed
and on the PATH of the machine the session runs on. In a WSL or SSH workspace the CLI runs on
that host, not on the Windows GUI machine.

### ACP agents (`/acp`)

```powershell
/acp copilot
/acp agy
/acp opencode
/acp codex
/acp cursor
```

Everything after `/acp` is the agent CLI to attach to. Five agents are built in, and BeagleTerm
adds the flags that put each into ACP mode:

| You type | Runs | Agent |
|----------|------|-------|
| `/acp copilot` | `copilot --acp --stdio` | GitHub Copilot CLI |
| `/acp agy` | `agy acp` | Google Antigravity CLI |
| `/acp opencode` | `opencode acp` | opencode (the picker's default choice) |
| `/acp codex` | `codex-acp` | Codex, through the official ACP adapter (install: `npm install -g @agentclientprotocol/codex-acp`) |
| `/acp cursor` | `agent acp` | Cursor CLI (install: `curl https://cursor.com/install -fsS \| bash`; it also ships with the Cursor app) |

Any other agent runs as you typed it, and flags you type are passed verbatim and never added
to (`/acp my-agent --serve`). Each agent uses its own sign-in; there is no API key or model
setting in BeagleTerm. Gemini CLI is end-of-life and replaced by Antigravity: use `/acp agy`.

**Bare `/acp` opens a picker.** It lists the built-in agents with their install hints, and the
agent this project last started on this host is already selected, so **Enter** starts it again.
Type to filter, use **Up**/**Down** to choose, **Esc** to cancel. The host that runs the session
remembers each project's last agent (`acp-agents.db` in its data directory), so every window and
`beaglectl` on that host see the same choice; a project with no history preselects opencode.
`/acp <name>` skips the picker. If the host has `BEAGLE_ACP_COMMAND` set, bare `/acp` starts that
command without asking. `beaglectl chat open --kind acp` without `--agent` starts the same agent
the picker would preselect.

If a built-in agent is not installed on the host that runs the session, the chat says how to
install it and sign in. For Copilot CLI that is `npm install -g @github/copilot` (or
`winget install GitHub.Copilot`, or `brew install --cask copilot-cli`), then running `copilot`
once and signing in with `/login`.

### Sessions survive the GUI

Agent chats live in the session server, not in the window. Reloading the GUI or losing a VPN
link detaches a chat rather than ending it, and a running agent keeps working. When you reconnect,
the chat reattaches with its transcript replayed. If the session server itself restarted, the
chat reopens read-only over the recorded conversation, with a Restart button that resumes the
provider's session where it can. Closing the chat (the close button, not a reload) is what ends
the agent.

### Copilot chats from older versions

Earlier versions ran GitHub Copilot through the Copilot SDK (`/pilot`). A desktop that still
holds one of those chats reopens it read-only over its saved transcript, with **Start an ACP
chat**, which opens `/acp copilot` beside it. Closing it removes it from the desktop; the
transcript stays on the host.

## Configuration

Agent behaviour is configured with environment variables, not a config file:

| Variable | Effect |
|----------|--------|
| `BEAGLE_ACP_COMMAND` | Agent CLI a bare `/acp` starts without opening the picker |

## Troubleshooting

**Claude does not start.** Check that the CLI is installed where the session runs:

```powershell
claude --version
```

**An ACP agent will not authenticate.** Sign in with the agent's own CLI (`copilot` then `/login`,
`agy`, `opencode auth login`, `agent login` for Cursor; Codex asks for a ChatGPT login, or reads
`CODEX_API_KEY` / `OPENAI_API_KEY`; Cursor also reads `CURSOR_API_KEY`); BeagleTerm uses its credentials.

**Unknown command.** A slash-shaped word that no command claims is reported as unknown with
suggestions. `/pilot` and `/copilot` are unknown: use `/acp copilot`.