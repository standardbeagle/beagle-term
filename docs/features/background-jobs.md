---
id: background-jobs
title: Background Jobs & PTY Sessions
sidebar_label: Background Jobs
sidebar_position: 7
---

# Background Jobs & PTY Sessions

Manage background processes and PTY sessions from BeagleTerm.

## Background Jobs

### Starting Background Jobs

```powershell
# Start a background job
Start-Job -Name "long-running" -ScriptBlock {
    while ($true) {
        Get-Random
        Start-Sleep -Seconds 1
    }
}

# Start with output capture
Start-Job -Name "collector" -ScriptBlock {
    Get-Process | Export-CliXml "processes.xml"
}
```

### Managing Jobs

```powershell
# List all jobs
Get-Job

# Get job output
Receive-Job -Name "long-running"

# Wait for job
Wait-Job -Name "long-running"

# Stop a job
Stop-Job -Name "long-running"

# Remove completed jobs
Get-Job | Where-Object {$_.State -eq "Completed"} | Remove-Job
```

### Background Sidebar

The Background Sidebar shows all running jobs:

```
┌─────────────────────────────────────┐
│  Background Jobs                     │
├─────────────────────────────────────┤
│  ● long-running      [Stop]  [View] │
│  ● collector         [Stop]  [View] │
├─────────────────────────────────────┤
│  ● PTY: htop        [Bring] [Stop] │
│  ● PTY: vim         [Bring] [Stop] │
└─────────────────────────────────────┘
```

## PTY Sessions

### Creating PTY Sessions

```powershell
# Start interactive PTY session
/pty

# Launch specific command in PTY
/x htop
/x vim
/x lazygit
/x ranger
/x mc
/x tmux
```

### PTY Session Management

| Command | Description |
|---------|-------------|
| `/x <command>` | Run command in PTY mode |
| `/pty` | Start persistent PTY session |
| `/bg` | Move current PTY to background |
| `/fg` | Bring background PTY to foreground |
| `/jobs` | List all background sessions |
| `/kill <id>` | Kill a background session |

### PTY Controls

Within a PTY session:

| Shortcut | Action |
|----------|--------|
| `Ctrl+A, D` | Detach from tmux |
| `Ctrl+A, X` | Kill current pane |
| `Ctrl+C` | Send interrupt signal |
| `Ctrl+Z` | Send stop signal |

## Process Monitoring

```powershell
# Monitor process CPU/Memory
Watch-BeagleProcess -Pid 12345

# List open files/handles
Get-BeagleHandles -Pid 12345

# Kill process tree
Invoke-BeagleKillTree -Pid 12345
```

## Configuration

```kdl
jobs {
    max-concurrent 10
    output-buffer 65536
    refresh-interval 1000

    sidebar {
        visible true
        width 300
        auto-refresh true
    }
}

pty {
    rows 24
    cols 80
    term "xterm-256color"
    shell "pwsh"

    mouse {
        enabled true
        timeout 100
    }
}
```
