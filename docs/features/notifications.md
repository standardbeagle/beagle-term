---
id: notifications
title: Notifications System
sidebar_label: Notifications
sidebar_position: 6
---

# Notifications System

BeagleTerm's notification system watches command output and alerts you based on patterns.

## Overview

The system uses watch rules to detect events in command output:

```
Command Output         →  Watch Rule Engine  →  Notification
───────────────────    ──────────────────    ─────────────
"Server ready"        →  server-ready       →  Success notification
"Error: ..."          →  error-pattern      →  Error notification
"Enter value:"        →  stdin-request      →  Input prompt
```

## Built-in Watch Rules

| Rule | Trigger | Action |
|------|---------|--------|
| `server-ready` | "Server running on", "Listening on" | Show ServerReadyWidget |
| `test-complete` | "Tests passed", "FAIL:" | Show TestResultWidget |
| `build-failed` | "Build failed", "error:" | Show CompilationErrorWidget |
| `stdin-request` | "Enter ", "Input:" | Show StdinPromptWidget |
| `compilation-error` | "error CS", "error:" | Show CompilationErrorWidget |
| `compilation-warning` | "warning CS", "warn:" | Show warning notification |

## Custom Watch Rules

### Creating Watch Rules

```kdl
notifications {
    watch-rules [
        {
            name "npm-install-complete"
            pattern "added \\d+ packages in"
            severity "success"
            action "notify"
        }
        {
            name "deployment-ready"
            pattern "Deployment complete"
            severity "info"
            action "open-url"
            url "http://localhost:3000"
        }
        {
            name "security-alert"
            pattern "SECURITY WARNING"
            severity "error"
            action "notify"
        }
    ]
}
```

### Watch Rule Syntax

```kdl
watch-rule "rule-name" {
    // Regex pattern to match (required)
    pattern "match pattern"

    // Severity level (default: info)
    severity "info" | "success" | "warning" | "error"

    // Action to take (default: notify)
    action "notify" | "widget" | "command" | "open-url" | "pipe"

    // Optional: Widget to display
    widget "CustomWidget"

    // Optional: Command to run
    command "echo 'matched'"

    // Optional: URL to open
    url "https://..."

    // Optional: Pipe output to command
    pipe-to "command --args"

    // Optional: Timeout in seconds
    timeout 30

    // Optional: Only match on stderr
    stderr false

    // Optional: Repeat matching
    repeat false
}
```

## Pipe Routing

Route command output to different handlers based on patterns.

### Pipe Configuration

```kdl
notifications {
    pipes [
        {
            name "log-output"
            pattern "^\\[LOG\\]"
            output "file"
            destination "~/logs/app.log"
        }
        {
            name "error-stream"
            pattern "ERROR|WARN"
            output "filter"
            filter { severity: "error" }
        }
        {
            name "json-data"
            pattern "^\\{"
            output "parse"
            format "json"
        }
    ]
}
```

### Using Pipes

```powershell
# Command with piped output
Invoke-Command | Out-BeaglePipe -Name "log-output"
```

## Notification Types

| Type | Icon | Sound | Description |
|------|------|-------|-------------|
| `info` | ℹ️ | None | General information |
| `success` | ✅ | Soft ding | Successful operations |
| `warning` | ⚠️ | Alert | Potential issues |
| `error` | ❌ | Error | Errors and failures |
| `inputRequired` | ⌨️ | Prompt | Requires user input |

## Managing Notifications

### Toast Notifications

Toast notifications appear in the corner:

```powershell
# Show toast
Show-BeagleToast -Message "Build complete" -Severity "success" -Duration 5000

# Show with action
Show-BeagleToast -Message "Server ready" -Action "Connect" -Url "http://localhost:3000"
```

### Notification Center

Click the bell icon to open the notification center:

- View all notifications
- Mark as read/dismiss
- Filter by type
- Clear history

### Notification Settings

```kdl
notifications {
    enabled true
    sound true
    toasts true
    center true

    // Quiet hours (no notifications)
    quiet-hours {
        enabled true
        start "22:00"
        end "08:00"
    }

    // Do not disturb modes
    focus-mode true  // Silence during focus
    presentation true // Silence during presentation
}
```

## Watch Rule Engine

### How It Works

```
┌─────────────────────────────────────────────────────┐
│ Watch Rule Engine                                   │
├─────────────────────────────────────────────────────┤
│  1. Receive command output stream                   │
│           ↓                                          │
│  2. Buffer output (configurable buffer size)        │
│           ↓                                          │
│  3. Match against watch rules (regex)              │
│           ↓                                          │
│  4. Execute rule action                            │
│           ↓                                          │
│  5. Continue or stop based on rule settings        │
└─────────────────────────────────────────────────────┘
```

### Performance

- **Buffer Size**: Configurable per rule (default: 4096 bytes)
- **Matching**: Optimized regex engine
- **Concurrent Rules**: All rules match in parallel

## Troubleshooting

### Notifications Not Triggering

```powershell
# List loaded watch rules
Get-BeagleWatchRules

# Test pattern matching
Test-BeagleWatchRule -Pattern "error" -Input "error occurred"

# Enable debug logging
Set-BeagleLogLevel -Level "debug"
```

### False Positives

```powershell
# Adjust pattern sensitivity
Edit-BeagleWatchRule -Name "my-rule" -Pattern "more specific pattern"
```
