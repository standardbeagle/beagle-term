# Widget System Domain Guide

You are working on BeagleTerm's rich object rendering (widget) system. Before making changes, review this checklist.

## Architecture Overview

PowerShell objects flow through a pipeline:
1. **PowerShellHost.ExecuteAsync()** — runs command, gets PSObjects
2. **IObjectTypeConverter.TryConvert()** — converts PSObject to ObjectData (checked in order)
3. **ObjectData** — sent to frontend via bridge as `ps.object` notification
4. **WidgetRenderer.svelte** — dispatches to correct widget component by `kind` string

## Key Files

### Backend (C#)
- `src/BeagleTerm.Core/PowerShell/Types/OutputTypes.cs` — ObjectData, ObjectKind enum, ColumnDef, ObjectAction
- `src/BeagleTerm.Core/PowerShell/IObjectTypeConverter.cs` — interface + ObjectTypeConverterHelpers
- `src/BeagleTerm.Services/Converters/*.cs` — 10 converters (Git, Api, Db, FileSystem, Process, PsBash, etc.)
- `src/BeagleTerm.Services/BeagleServices.cs` — converter registration array (ORDER MATTERS)
- `src/BeagleTerm.Core/PowerShell/OutputTypeRegistry.cs` — cmdlet->output type for completions

### Frontend (Svelte)
- `src/lib/components/widgets/WidgetRenderer.svelte` — dynamic widget dispatch + caching
- `src/lib/components/widgets/*.svelte` — individual widget components
- `src/lib/types/index.ts` — ObjectData, WidgetKind TypeScript types

## Adding a New Widget — Full Checklist

### Backend
- [ ] Add enum value to `ObjectKind` in `OutputTypes.cs`
- [ ] Create converter in `src/BeagleTerm.Services/Converters/XxxObjectConverter.cs`
  - [ ] Implement `IObjectTypeConverter.TryConvert(PSObject)`
  - [ ] Match on `psObject.TypeNames.Any(t => t == "BeagleXxx")` or `"PsBash.Xxx"`
  - [ ] Use `GetPsProperty()` for safe property extraction
  - [ ] Use `BuildObjectData()` from ObjectTypeConverterHelpers
  - [ ] Define columns (ColumnDef[]) and column values matching widget expectations
  - [ ] Set `Widget = "xxx"` (matches frontend WidgetRenderer key)
  - [ ] Add ObjectActions for interactive operations (edit, copy, execute)
- [ ] Register converter in `BeagleServices.Converters` array — ORDER MATTERS (specific before generic)
- [ ] Add output types to `OutputTypeRegistry.WellKnownOutputTypes` for pipeline completions
- [ ] If new alias: add to `CommandAliasResolver.AliasToCmdlet` for PTY routing

### Frontend
- [ ] Create `XxxWidget.svelte` in `src/lib/components/widgets/`
  - [ ] Accept `data: Record<string, unknown>` via $props
  - [ ] Use scoped `<style>` with CSS custom properties for theming
- [ ] Add loader to `WidgetRenderer.svelte` widgetLoaders map:
  ```typescript
  xxx: () => import('./XxxWidget.svelte'),
  ```
- [ ] Add to `WidgetKind` type in `types/index.ts`
- [ ] Write Vitest tests for the widget component

## ObjectData Structure

```csharp
record ObjectData {
  string Id;           // GUID
  string TypeName;     // PSTypeName (e.g., "BeagleGitCommit", "PsBash.LsEntry")
  string DisplayName;  // User-friendly name
  ObjectKind Kind;     // Enum value
  string? Widget;      // Frontend component key (e.g., "fileGrid", "processGrid")
  Dictionary<string, object?> Properties;  // All extracted properties
  List<ColumnDef> Columns;    // Table column definitions
  List<string> ColumnValues;  // Values matching Columns order
  List<ObjectAction> Actions; // Interactive actions (edit, copy, execute)
  string? Path;        // For expandable filesystem objects
  bool IsExpandable;   // Can user drill down?
}
```

## ObjectAction Types

```csharp
ActionType = "execute"  // Value is PS command template with {PropertyName} placeholders
ActionType = "copy"     // Value is text to copy to clipboard
ActionType = "edit"     // Value is file path to open in editor
ActionType = "download" // Value is file path to download
```

## PSTypeName Convention

- Beagle services: `"BeagleXxx"` (e.g., BeagleFileEntry, BeagleGitCommit)
- ps-bash: `"PsBash.Xxx"` (e.g., PsBash.LsEntry, PsBash.GrepMatch)
- Plugin widgets: `"__BeagleWidget"` with widget property

## Converter Helpers

```csharp
// Safe property access
string? GetPsProperty(PSObject psObject, string propertyName)

// Extract all non-PS-prefixed properties
Dictionary<string, object?> ExtractProperties(PSObject psObject)

// Build complete ObjectData
ObjectData BuildObjectData(PSObject, ObjectKind, widget, displayName, columns, columnValues, ...)

// Common action templates
ObjectAction OpenFileAction, EditFileAction, ViewFileAction, CopyPathAction, CdAction
```

## Testing Requirements

- Test converter with mock PSObjects carrying expected TypeNames
- Verify property mapping (PSObject properties -> ObjectData columns)
- Frontend widget tests with Vitest
- All 1751+ frontend tests must pass after changes
- Test ObjectAction templates resolve correctly

## Common Pitfalls

- Converter order in BeagleServices.Converters matters — first match wins
- Returning null from TryConvert falls through to next converter (intended for unknown types)
- Types without converters render as plain text via .ToString() / .BashText (not an error)
- Widget key must match exactly between C# Widget property and WidgetRenderer loader key
- ColumnDef.Name must match the key used in Properties dictionary for action templates
