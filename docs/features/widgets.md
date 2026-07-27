---
id: widgets
title: Widget System
sidebar_label: Widget System
sidebar_position: 4
---

# Widget System

BeagleTerm renders PowerShell output as interactive widgets instead of plain text.

## Overview

The widget system transforms structured PowerShell output into rich UI components:

```
Raw PowerShell Output          BeagleTerm Widget
─────────────────────         ─────────────────
Server started on             ┌─────────────────────┐
port 3000                     │  Server Ready       │
                            │  ─────────────────   │
                            │  ● Running           │
                            │  Port: 3000          │
                            │  URL: http://local...│
                            │  [Connect]  [Restart]│
                            └─────────────────────┘
```

## Built-in Widgets

### ServerReadyWidget

Displays dev server status with connection actions.

```powershell
Invoke-BeagleWaitForServer -Url "http://localhost:3000"
```

**Features:**
- Live status indicator
- Connect button to open URL
- Restart button
- Auto-refresh option

### TestResultWidget

Shows test results with pass/fail counts and navigation.

```powershell
Invoke-BeagleTestRunner -Command "npm test"
```

**Features:**
- Pass/fail/skip counts
- Test suite breakdown
- Click to view details
- Export results

### BuildResultWidget

Displays build status and duration.

```powershell
Invoke-BeagleBuildRunner -Command "dotnet build"
```

**Features:**
- Success/failure status
- Build duration
- Output file links
- Error details on failure

### CompilationErrorWidget

Shows compiler errors with source navigation.

```powershell
Invoke-BeagleBuildRunner -Command "go build"
```

**Features:**
- Error/warning counts
- File and line number links
- Error message expansion
- Quick fix suggestions

### ProgressWidget

Renders progress bars for long operations.

```powershell
Invoke-BeagleProgress -Activity "Installing packages" -Status "Running"
```

**Features:**
- Multiple progress styles
- Status messages
- Time estimates
- Cancel button

### StdinPromptWidget

Interactive stdin input for CLI tools.

```powershell
Invoke-BeagleInteractiveCommand -Command "npm init"
```

**Features:**
- Text input field
- Submit/cancel buttons
- Password masking option
- Default value support

### ServiceStatusWidget

Displays service status with actions.

```powershell
Get-Service | Format-BeagleServiceStatus
```

**Features:**
- Status indicators (running/stopped)
- Start/Stop/Restart actions
- Service details panel
- Dependencies visualization

### GitStatusWidget

Rich git status display (see [Git Integration](/features/git-integration))

### GitDagWidget

Interactive commit graph (see [Git Integration](/features/git-integration))

### GitBlameWidget

Line-by-line blame viewer (see [Git Integration](/features/git-integration))

### GitBisectWidget

Interactive bisect session (see [Git Integration](/features/git-integration))

## Widget Display

### Output Type Mapping

BeagleTerm automatically maps PowerShell types to widgets:

| PowerShell Type | Widget |
|-----------------|--------|
| `ServerReady` | `ServerReadyWidget` |
| `TestResult` | `TestResultWidget` |
| `BuildResult` | `BuildResultWidget` |
| `CompilationError` | `CompilationErrorWidget` |
| `ProgressRecord` | `ProgressWidget` |
| `StdinRequest` | `StdinPromptWidget` |
| `ServiceController[]` | `ServiceStatusWidget` |
| `PSGitStatus` | `GitStatusWidget` |
| `PSGitCommit[]` | `GitDagWidget` |
| `PSGitBlameLine[]` | `GitBlameWidget` |
| Default | `ObjectTableWidget` |

### Forcing Widget Display

```powershell
# Force specific widget
Get-Process | Format-BeagleWidget -Widget "ObjectTableWidget"

# List available widgets
Get-BeagleWidgetList
```

## Creating Custom Widgets

See the [Plugin Development](/plugins/manifest) guide for creating custom widgets.

## Widget Configuration

```kdl
widgets {
    default "ObjectTableWidget"
    max-height 500
    auto-refresh true
    refresh-interval 5000

    options {
        show-headers true
        sortable true
        filterable true
        exportable true
    }

    theme {
        compact false
        animations true
    }
}
```

## Widget Lifecycle

```
┌─────────────────────────────────────────────────────┐
│ Widget Lifecycle                                     │
├─────────────────────────────────────────────────────┤
│  1. PowerShell outputs object                       │
│           ↓                                         │
│  2. Backend detects output type                    │
│           ↓                                         │
│  3. Select appropriate widget renderer             │
│           ↓                                         │
│  4. Serialize widget state to JSON                 │
│           ↓                                         │
│  5. Frontend renders widget                         │
│           ↓                                         │
│  6. Widget receives user interactions               │
│           ↓                                         │
│  7. Events sent back to backend                     │
│           ↓                                         │
│  8. Widget updates or closes                       │
└─────────────────────────────────────────────────────┘
```

## Widget Events

Widgets emit and receive events:

```typescript
// Widget sends event
widget.send('action', { type: 'connect', url: 'http://localhost:3000' });

// Frontend receives and processes
Events.On('beagle:widget:action', (data) => {
  if (data.type === 'connect') {
    openBrowser(data.url);
  }
});
```

## Troubleshooting

### Widget Not Rendering

```powershell
# Check output type is registered
Get-BeagleOutputTypeRegistry

# Verify widget is loaded
Get-BeagleLoadedWidgets

# Force re-render
Clear-WidgetCache
```

### Widget Not Responding

- Check browser console for errors
- Verify WebSocket connection is active
- Restart widget: `/widget-restart`
