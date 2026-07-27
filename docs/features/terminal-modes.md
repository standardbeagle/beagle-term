---
id: terminal-modes
title: Terminal Modes
sidebar_label: Terminal Modes
sidebar_position: 1
---

# Terminal Modes

BeagleTerm supports two terminal modes, each optimized for different use cases.

## Rich Mode (Default)

In Rich Mode, PowerShell output is rendered as structured widgets instead of raw text.

### Features

- **Object Rendering**: PowerShell objects are automatically formatted as rich UI components
- **Interactive Widgets**: Clickable widgets with buttons, inputs, and visualizations
- **Syntax Highlighting**: Colors for different output types
- **Type-Aware Display**: Different display formats for different data types

### Example Output

```powershell
# Traditional terminal shows:
PS> Get-Process | Select-Object -First 3

Handles  NPM(K)    PM(K)      WS(K)     CPU(s)     Id  SI ProcessName
-------  ------    -----      -----     ------     --  -- -----------
    234      12    45232      18240       0.45    123   1 powershell
    156       8    28976      12488       0.23    456   2 code
     89       4    12340       5678       0.12    789   3 explorer
```

```powershell
# BeagleTerm Rich Mode shows:
# Interactive process cards with memory/CPU graphs
# Sortable tables with inline filtering
# Quick actions (End Process, Suspend, Resume)
```

### When to Use Rich Mode

- Interactive PowerShell sessions
- Development workflows with frequent object inspection
- Git operations (status, log, blame)
- Monitoring server readiness
- Reviewing test results

## PTY Mode

In PTY Mode, BeagleTerm provides full TUI applications.

 terminal emulation for### Features

- **Full Terminal Emulation**: xterm.js-based terminal
- **ANSI Code Support**: Colors, cursor movement, screen clearing
- **Alternate Screen Buffer**: Seamless TUI app switching
- **Mouse Support**: Clickable elements in TUI apps

### Launching PTY Mode

```powershell
# Launch a single command in PTY mode
/x htop
/x vim
/x lazygit
/x ranger

# Start an interactive PTY session
/pty
```

### Auto-Detection

BeagleTerm automatically detects TUI applications:

1. **Command Analysis**: Examines the command for known TUI patterns
2. **Environment Detection**: Checks for TERM environment variable
3. **Runtime Detection**: Monitors for alternate screen buffer changes

### PTY Session Commands

| Command | Description |
|---------|-------------|
| `/x <command>` | Run command in PTY mode |
| `/pty` | Start persistent PTY session |
| `/bg` | Move current PTY to background |
| `/fg` | Bring background PTY to foreground |
| `/exit` | Close PTY session |

### TUI App Compatibility

| Application | Status | Notes |
|-------------|--------|-------|
| htop | Full | All features work |
| vim | Full | Full keybinding support |
| neovim | Full | LSP integration supported |
| lazygit | Full | Git integration works |
| ranger | Full | Mouse selection works |
| tmux | Full | Session management works |
| gitui | Full | Keyboard navigation works |

## Mode Switching

### From Rich to PTY

```powershell
# Launch a specific command in PTY mode
/x npm run dev

# Start interactive PTY session
/pty
```

### From PTY to Rich

```powershell
# Type exit in PTY session
exit

# Or use the keyboard shortcut
Ctrl+D (if shell supports EOF)
```

### Mode Indicator

The status bar shows the current mode:

- **Rich**: Standard terminal icon
- **PTY**: Terminal with cursor indicator

## Technical Details

### Rich Mode Architecture

```
┌─────────────────────────────────────┐
│   PowerShell Host (.NET Backend)    │
│  - Pipeline Execution              │
│  - Object Serialization            │
│  - Type Analysis                   │
├─────────────────────────────────────┤
│        JSON-RPC over WebSocket       │
├─────────────────────────────────────┤
│      Svelte Frontend Widgets         │
│  - ObjectTree                      │
│  - DataTable                       │
│  - ProgressBar                     │
│  - Interactive Components          │
└─────────────────────────────────────┘
```

### PTY Mode Architecture

```
┌─────────────────────────────────────┐
│       PTY Session Manager            │
│  - PTY Creation (Porta.Pty)         │
│  - ANSI Code Parsing                 │
│  - Alternate Screen Detection        │
├─────────────────────────────────────┤
│         xterm.js Frontend            │
│  - Terminal Emulation               │
│  - Mouse Input                       │
│  - Selection Handling               │
├─────────────────────────────────────┤
│      Native PTY Bridge               │
│  - Cross-platform PTY               │
│  - Signal Handling                   │
│  - Window Resize                     │
└─────────────────────────────────────┘
```

## Troubleshooting

### TUI App Doesn't Work

```powershell
# Check PTY is working
/x echo "test"

# Verify TERM variable
/x printenv TERM

# Set explicit TERM
/x env TERM=xterm-256color htop
```

### Mouse Not Working in TUI

```powershell
# Ensure xterm-mouse-mode is enabled
/xhtop

# Check if app supports mouse
/xinfocmp $TERM
```

### Slow PTY Startup

```powershell
# Use lightweight shell
/x sh -c "command"

# Check for initialization scripts
/x env
```
