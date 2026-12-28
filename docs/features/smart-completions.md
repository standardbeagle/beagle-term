---
id: smart-completions
title: Smart Tab Completion
sidebar_label: Smart Completions
sidebar_position: 2
---

# Smart Tab Completion

BeagleTerm provides tab completion that understands PowerShell pipeline context.

## Overview

The session server includes completion by default, with nothing to load, enable, or configure. BeagleTerm inspects the PowerShell pipeline to suggest next commands, type-specific filters, and object properties. Outside a pipe position, it also merges matching history commands with PowerShell's own completions.

## Features

### Pipeline Context Awareness

Immediately after a pipe, Tab suggests common pipeline commands. Once you enter a command such as `Where-Object` or `Select-Object`, BeagleTerm uses the upstream output type to suggest filters or properties. If pipeline analysis produces no suggestions at the pipe, the fallback list contains at most 15 entries.

```powershell
Get-ChildItem | <Tab>
```

### Type-Specific Filters

BeagleTerm suggests filter expressions based on the upstream object type:

| Upstream Type | Suggested Filters |
|---------------|-------------------|
| `FileInfo` | `Where-Object { $_.Name -match 'pattern' }`, `Select-Object Name, Length` |
| `DirectoryInfo` | `Where-Object { $_.Name -match 'pattern' }`, `Select-Object Name, FullName` |
| `Process` | `Where-Object {$_.CPU -gt 10}`, `Sort-Object CPU -Descending` |
| `ServiceController` | `Where-Object { $_.Status -eq 'Running' }`, `Where-Object { $_.StartType -eq 'Automatic' }` |
| `DateTime` | `Where-Object { $_ -gt (Get-Date).AddDays(-1) }`, `Where-Object { $_.DayOfWeek -eq 'Monday' }` |
| `String` | `Where-Object { $_ -match 'pattern' }`, `Where-Object { $_.Length -gt 0 }` |

Types from BeagleTerm's own commands also have filter suggestions, including git commits and branches, API responses, database results, and code symbols.

### Property Completions

After `Select-Object`, Tab suggests property names for the upstream object type. After `Where-Object`, it suggests filter expressions.

```powershell
# Shows all available properties for Process objects
Get-Process | Select-Object -Property <Tab>

# Also works with calculated properties
Get-Process | Select-Object @{N="Name";E={$_.Name}}, <Tab>
```

### History-Based Completions

Outside a pipe position, Tab can suggest command continuations and parameter values from your history. BeagleTerm lists smart pipeline suggestions first, then history suggestions, then PowerShell's own completions, removing duplicates.

```powershell
# Suggests arguments previously used with Get-ChildItem
Get-ChildItem <Tab>
```

## Usage Examples

### Basic Command Completion

```powershell
Get-<Tab>           # Shows all Get-* cmdlets
Get-Proc<Tab>       # Completes to Get-Process
Get-Process -<Tab>  # Shows process-related parameters
```

### Pipeline Completion

```powershell
# Context-aware after Get-ChildItem
Get-ChildItem *.ps1 | Where-Object { $<Tab>
# Suggests: $_.Name, $_.Length, $_.LastWriteTime, etc.

Get-ChildItem -Recurse | Select-Object -Property <Tab>
# Suggests: Name, FullName, Length, LastWriteTime, Attributes
```

## Custom Completions

Use `Register-ArgumentCompleter` to add custom tab completion for your commands:

```powershell
Register-ArgumentCompleter -CommandName Get-Report -ParameterName Name -ScriptBlock {
    param($commandName, $parameterName, $wordToComplete, $commandAst, $fakeBoundParameters)
    'daily', 'weekly', 'monthly' | Where-Object { $_ -like "$wordToComplete*" }
}
```
