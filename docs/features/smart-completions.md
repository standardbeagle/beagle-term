---
id: smart-completions
title: Smart Tab Completion
sidebar_label: Smart Completions
sidebar_position: 2
---

# Smart Tab Completion

BeagleTerm provides intelligent tab completion that understands PowerShell pipeline context.

## Overview

Unlike traditional tab completion, BeagleTerm analyzes the pipeline to provide context-aware suggestions based on what the previous command outputs.

## Features

### Pipeline Context Awareness

BeagleTerm tracks output types through the pipeline:

```powershell
# After Get-ChildItem, completion suggests files/directories
Get-ChildItem | <Tab>

# After Get-Content, completion suggests text processing cmdlets
Get-Content config.json | <Tab>

# After Get-Process, completion suggests process properties
Get-Process | <Tab>
```

### Type-Specific Filters

Automatic filter suggestions based on object type:

| Upstream Type | Suggested Filters |
|---------------|------------------|
| `FileInfo` | `Where-Object {$_.Name -match "..."}`, `Select-Object Name, Length` |
| `Process` | `Where-Object {$_.CPU -gt 10}`, `Sort-Object CPU -Descending` |
| `ServiceController` | `Where-Object {$_.Status -eq "Running"}` |
| `DateTime` | `AddDays`, `AddHours`, `ToString` |
| `String` | `Split`, `Trim`, `Replace`, `Substring` |

### Property Completions

After `Select-Object` or pipeline commands, get property names:

```powershell
# Shows all available properties for Process objects
Get-Process | Select-Object -Property <Tab>

# Also works with calculated properties
Get-Process | Select-Object @{N="Name";E={$_.Name}}, <Tab>
```

### History-Based Completions

Suggestions from your command history:

```powershell
# Previous similar commands
<Tab>  # Shows recently used commands starting with same text

# Cross-session history
Invoke-History -Id 42
```

## Usage Examples

### Basic Command Completion

```powershell
Get-<Tab>           # Shows all Get-* cmdlets
Get-Proc<Tab>       # Completes to Get-Process
Get-Process -<Tab>   # Shows process-related parameters
```

### Pipeline Completion

```powershell
# Context-aware after Get-ChildItem
Get-ChildItem *.ps1 | Where-Object { $<Tab>
# Suggests: $_.Name, $_.Length, $_.LastWriteTime, etc.

Get-ChildItem -Recurse | Select-Object -Property <Tab>
# Suggests: Name, FullName, Length, LastWriteTime, Attributes
```

### Smart Pipe Commands

BeagleTerm detects common patterns and offers quick fixes:

```powershell
# Pattern: Get-Item | Select -First 1
# Suggests: "Press Tab to execute immediately"

# Pattern: Get-ChildItem -Filter *.log
# Suggests: "Use Where-Object for complex filters"
```

## Configuration

Enable or disable specific completion types:

```kdl
completion {
    pipeline-aware true
    property-completion true
    history-completion true
    quick-pipe true
    max-suggestions 20
}
```

## Technical Architecture

```
┌──────────────────────────────────────────────────────┐
│            Pipeline Context Analyzer                  │
│  ┌─────────────┐  ┌─────────────┐  ┌─────────────┐  │
│  │ AST Parser  │  │ Type Tracker│  │ History     │  │
│  │             │  │             │  │ Analyzer    │  │
│  └─────────────┘  └─────────────┘  └─────────────┘  │
├──────────────────────────────────────────────────────┤
│              Completion Provider                      │
│  ┌─────────────┐  ┌─────────────┐  ┌─────────────┐  │
│  │ Cmdlet      │  │ Property    │  │ Filter      │  │
│  │ Provider    │  │ Provider    │  │ Provider    │  │
│  └─────────────┘  └─────────────┘  └─────────────┘  │
├──────────────────────────────────────────────────────┤
│               Svelte Frontend UI                      │
│  ┌─────────────┐  ┌─────────────┐  ┌─────────────┐  │
│  │ Dropdown    │  │ Inline      │  │ Description │  │
│  │ Menu        │  │ Suggestions │  │ Panel       │  │
│  └─────────────┘  └─────────────┘  └─────────────┘  │
└──────────────────────────────────────────────────────┘
```

## Troubleshooting

### Completions Not Working

```powershell
# Verify completion module is loaded
Get-Module | Where-Object {$_.Name -like "*omplete*"}

# Re-enable completions
Enable-Completion
```

### Wrong Type Detection

```powershell
# Force type refresh
Clear-PipelineCache
```

### Custom Completions

Add custom tab completion for your functions:

```powershell
function Install-Module {
    [ArgumentCompleter(
        Parameter = 'Name',
        Command = 'Install-Module',
        ScriptBlock = {
            param($command, $parameter, $wordToComplete, $commandAst)
            Get-Package -ProviderName PowerShellGet -Name "$wordToComplete*"
        }
    )]
    param([string]$Name)
    # ...
}
```
