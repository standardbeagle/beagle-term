---
id: quick-start
title: Quick Start
sidebar_position: 3
---

# Quick Start Guide

Welcome to BeagleTerm! This guide will help you get up and running quickly.

## Launching BeagleTerm

After installation, launch BeagleTerm on Linux or macOS:

```bash
beagleterm
```

On Windows, open `BeagleTerm` from the Start Menu.

On first launch, you'll see the main terminal interface.

## Basic Terminal Usage

BeagleTerm behaves like a standard terminal with some enhancements.

### Running Commands

```powershell
# Standard PowerShell commands work as expected
Get-Process | Select-Object -First 5

# Git commands show rich output
git status
git log --oneline -5
```

### Tab Completion

Press `Tab` for intelligent completion:

- **Command completion**: Type `Get-Proc<Tab>` → `Get-Process`
- **Parameter completion**: `Get-Process -Name <Tab>`
- **Pipeline completion**: `Get-Content file.txt | <Tab>`

### Keyboard Shortcuts

| Shortcut | Action |
|----------|--------|
| `Ctrl+Shift+C` | Copy selected text |
| `Ctrl+Shift+V` | Paste from clipboard |
| `Ctrl+L` | Clear screen (as `clear` does): finished output is removed for good, running terminals go to the dock, and your command history stays |
| `Ctrl+R` | Reverse search history |
| `Ctrl+Shift+D` | Send the terminal you are using to the dock, or the process in front (works inside a running program too). On a finished block, clears that block; at the prompt, clears all finished output |
| `Ctrl+Shift+F` | Into the dock: arrows pick a docked process, `Enter` brings it back, `Delete` shuts it down, `Esc` returns |
| `F1` | Every app shortcut |

### The leader key

Press `Ctrl+'`, then one or two keys. It works inside a running program too (vim, Claude Code, a shell), because only the leader itself is taken. Pause after it and a menu lists the keys; type from memory and nothing appears.

The most used commands are one key (by default `f` new terminal, `j` next desktop, `;` previous desktop, `s` split). The rest sit in groups (`+pane`, `+desktop`, `+view`, …). `Backspace` goes up, `Esc` cancels, `?` shows every key on one printable sheet. `Ctrl+'` twice sends the chord to the program.

`Ctrl+B`, the old prefix, goes to the program again. Settings → Terminal → Leader key puts it back. Your keys, how they are chosen and `keys.kdl` are in [the leader key](../features/leader-key.md).

## Switching to PTY Mode

For TUI applications, switch to raw PTY mode:

```powershell
# Launch a TUI app in PTY mode
/x htop

# Launch vim
/x vim
```

A PTY block ends when its program exits. There is no `/exit` command.

## Using AI Features

### Claude CLI Integration

```powershell
# Start a Claude session
/claude

# Or use Claude for a single task
/claude "Review this PowerShell script"
```

### ACP Agents (GitHub Copilot CLI, Antigravity, opencode)

```powershell
# GitHub Copilot CLI as an ACP agent (runs `copilot --acp --stdio`)
/acp copilot

# Google Antigravity (`agy acp`)
/acp agy

# Bare /acp runs BEAGLE_ACP_COMMAND when set; otherwise it opens an agent picker
# with this project's last agent preselected (else opencode) and starts nothing until you choose
/acp

# Codex (through `codex-acp`) or Cursor CLI (`agent acp`)
/acp codex
/acp cursor
```

## Managing Background Jobs

```powershell
# Start a background job
Start-Job { while ($true) { Get-Random } } -Name "random"

# List background jobs
Get-Job

# View output
Receive-Job -Name "random"

# Stop a job
Stop-Job -Name "random"
```

## Widget Interaction

Object output renders as tables, and `git status` and related commands open a git panel
beside the terminal. See [Widgets](/features/widgets) for what exists and what each one does.

## Next Steps

- Explore [Terminal Modes](/features/terminal-modes) to understand rich vs PTY mode
- Learn about [Smart Completions](/features/smart-completions)
- Discover [AI Integration](/features/ai-integration)
- Extend with [Plugins](/plugins/manifest)
