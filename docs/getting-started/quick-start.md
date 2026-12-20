---
id: quick-start
title: Quick Start
sidebar_position: 3
---

# Quick Start Guide

Welcome to BeagleTerm! This guide will help you get up and running quickly.

## Launching BeagleTerm

After installation, launch BeagleTerm:

```bash
beagle-term
```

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
| `Ctrl+L` | Clear screen (as `clear` does): finished output folds away, running terminals go to the dock |
| `Ctrl+U` | Clear line before cursor |
| `Ctrl+K` | Clear line after cursor |
| `Ctrl+R` | Reverse search history |
| `F7` | Show command history |
| `Ctrl+Shift+D` | Send the terminal you are using to the dock, or the process in front (works inside a running program too). On a finished block, clears that block; at the prompt, clears all finished output |
| `Ctrl+Shift+F` | Into the dock: arrows pick a docked process, `Enter` brings it back, `Delete` shuts it down, `Esc` returns |
| `F1` | Every app shortcut |

### The prefix key

Like tmux: press `Ctrl+B`, then one key. It works inside a running program too (vim, Claude Code, a shell), because only the prefix itself is taken. While it waits for the key, a small indicator shows; it gives up on `Esc`, on any other key, or after 2 seconds.

| After `Ctrl+B` | Action |
|----------|--------|
| `d` | Send the process in front to the dock |
| `e` or `Tab` | Into the dock |
| arrows | Move to the pane in that direction |
| `n` / `p` | Next / previous desktop |
| `c` | New process |
| `x` | Kill the process in front (asks first) |
| `z` | Fullscreen the pane, or the live terminal block (again to restore) |
| `s` | Split |
| `b` | Collapse / expand the sidebar (this was `Ctrl+B` on its own) |
| `?` | List these keys |
| `Ctrl+B` | Send `Ctrl+B` itself to the program — how a tmux running inside a terminal gets its prefix |

Settings → Terminal → Prefix key moves it to `Ctrl+A`, `Ctrl+Space` or `Ctrl+]`, or turns it off.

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

# Google Antigravity (`agy acp`), or opencode (`opencode acp`, the default for a bare /acp)
/acp agy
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
