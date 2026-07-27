---
id: ai-integration
title: AI Integration
sidebar_label: AI Integration
sidebar_position: 5
---

# AI Integration

BeagleTerm integrates with AI assistants for enhanced productivity.

## Claude CLI Integration

### Overview

BeagleTerm provides full bidirectional streaming integration with the Claude CLI.

### Usage

```powershell
# Start interactive Claude session
/claude

# Ask a single question
/claude "Review my PowerShell script for best practices"

/claude "Write a function to parse CSV files"

# Claude can execute commands
/claude >
ls -la
pwd
```

### Features

- **Rich Output**: Claude's responses display with syntax highlighting
- **Command Execution**: Claude can run commands with your approval
- **File Editing**: Claude can read and modify files
- **Streaming**: Real-time response streaming
- **Session Memory**: Claude remembers context within session

### Configuration

```kdl
ai {
    claude {
        enabled true
        command "claude"
        stream true
        workdir "."
        auto-approve false
        max-output 100000
    }
}
```

### Commands

| Command | Description |
|---------|-------------|
| `/claude` | Start Claude session |
| `/claude <question>` | Ask single question |
| `/c` | Alias for /claude |
| `/c quit` | End Claude session |

### Session Management

```powershell
# Claude session commands
/claude /session list      # List all sessions
/claude /session new       # Create new session
/claude /session load 3    # Load session by ID
/claude /session save     # Save current session
/claude /session compact   # Compact memory
/claude /session clear     # Clear session
```

## GitHub Copilot Integration

### Overview

BeagleTerm integrates with GitHub Copilot SDK for chat-based AI assistance.

### Usage

```powershell
# Start Copilot chat session
/copilot

# Ask a question
/copilot "How do I filter an array in PowerShell?"
```

### Features

- **Chat Interface**: Interactive chat with Copilot
- **Tool Execution**: Copilot can suggest and execute commands
- **Reasoning Display**: Shows Copilot's reasoning process
- **Session Management**: Multiple chat sessions

### Configuration

```kdl
ai {
    copilot {
        enabled true
        api-key "${env:GITHUB_TOKEN}"
        model "gpt-4"
        temperature 0.7
        max-tokens 4000
    }
}
```

### Commands

| Command | Description |
|---------|-------------|
| `/copilot` | Start Copilot chat |
| `/copilot <question>` | Ask single question |
| `/cp` | Alias for /copilot |
| `/cp new` | New chat session |
| `/cp history` | Show chat history |

### Tool Execution Tracking

BeagleTerm displays Copilot's tool usage:

```
┌─────────────────────────────────────────────────────┐
│  Copilot is thinking...                              │
├─────────────────────────────────────────────────────┤
│  🔧 Tool: bash                                       │
│  Command: Get-ChildItem -Filter *.ps1 | Measure-Object │
│  Status: ● Completed                                 │
│  Output: 42 files                                    │
├─────────────────────────────────────────────────────┤
│  Reasoning: I'm analyzing your PowerShell scripts...  │
└─────────────────────────────────────────────────────┘
```

## AI Command Reference

### Claude Commands

| Syntax | Description |
|--------|-------------|
| `/claude [text]` | Send message to Claude |
| `/claude /help` | Show Claude help |
| `/claude /approve` | Approve pending command |
| `/claude /deny` | Deny pending command |
| `/claude /exit` | End session |

### Copilot Commands

| Syntax | Description |
|--------|-------------|
| `/copilot [text]` | Send message to Copilot |
| `/copilot /new` | Start new session |
| `/copilot /continue` | Continue last conversation |
| `/copilot /fix [file]` | Ask Copilot to fix file |
| `/copilot /explain [code]` | Explain selected code |

## Architecture

```
┌─────────────────────────────────────────────────────┐
│              Svelte Frontend                         │
│  ┌─────────────┐  ┌─────────────┐  ┌─────────────┐  │
│  │ ChatPanel  │  │ SessionMgr  │  │ ToolDisplay │  │
│  └─────────────┘  └─────────────┘  └─────────────┘  │
├─────────────────────────────────────────────────────┤
│              WebSocket Transport                    │
├─────────────────────────────────────────────────────┐
│              .NET Backend                            │
│  ┌─────────────┐  ┌─────────────┐  ┌─────────────┐  │
│  │ ClaudeSess  │  │ CopilotSvc  │  │ EventRouter │  │
│  └─────────────┘  └─────────────┘  └─────────────┘  │
├─────────────────────────────────────────────────────┤
│              External Services                       │
│  ┌─────────────┐  ┌─────────────┐  ┌─────────────┐  │
│  │ Claude CLI  │  │ Copilot SDK │  │ GitHub API │  │
│  └─────────────┘  └─────────────┘  └─────────────┘  │
└─────────────────────────────────────────────────────┘
```

## Troubleshooting

### Claude Not Connecting

```powershell
# Verify Claude CLI is installed
claude --version

# Check configuration
Get-BeagleAIConfig

# Test connection
/claude --version
```

### Copilot Authentication

```powershell
# Verify GitHub token
echo $env:GITHUB_TOKEN | Invoke-BeagleTestToken

# Re-authenticate
/copilot /reauth
```

### Session Issues

```powershell
# Clear session cache
Remove-BeagleSessionCache

# Reset all AI settings
Reset-BeagleAISettings
```

## Best Practices

1. **Use Claude for complex tasks**: Claude is better suited for multi-step operations
2. **Use Copilot for quick help**: Copilot is faster for simple questions
3. **Approve commands carefully**: Always review Claude's suggested commands
4. **Use sessions for context**: Reuse sessions for related work
