---
id: development
title: Plugin Development Guide
sidebar_label: Development Guide
sidebar_position: 2
---

# BeagleTerm Plugin Development Guide

## Overview

BeagleTerm plugins extend the terminal with custom widgets that render rich, interactive UI for structured data. A plugin consists of:

- A **manifest** (`manifest.kdl`) declaring the plugin metadata and widgets
- Optional **Svelte 5 widget components** compiled to ES module bundles
- Optional **PowerShell functions** that emit objects targeting the widget

When a PowerShell command returns an object with a `__BeagleWidget` property, the output block displays it as an ordinary object row. BeagleTerm opens a matching registered plugin widget in a widget panel only when the object also has a non-empty string `RepoPath` property.

## Quick Start

Use the scaffold script to create a new plugin:

```bash
./tools/create-beagle-plugin.sh my-widget
cd my-widget
pnpm install
```

Edit `src/Widget.svelte`, then build and install:

```bash
pnpm run build
cp -r . ~/.beagleterm/plugins/my-widget
```

Restart BeagleTerm to load the plugin.

## Plugin Structure

```
my-widget/
  manifest.kdl        # Plugin metadata and widget declarations
  package.json         # Node.js project with build scripts
  vite.config.ts       # Vite config for ES module library output
  tsconfig.json        # TypeScript configuration
  src/
    Widget.svelte      # Svelte 5 widget component
  dist/                # Build output (created by pnpm run build)
    widget.js          # ES module bundle loaded by BeagleTerm
```

## Manifest Reference

The manifest uses [KDL](https://kdl.dev/) format. All fields are inside a top-level `plugin` block.

```kdl
plugin {
  // Required fields
  name "my-widget"                   // Unique plugin identifier (kebab-case)
  version "1.0.0"                    // Semantic version

  // Optional metadata
  author "Your Name"
  description "What this plugin does"
  license "MIT"

  // Widget declarations (optional; only name and version are required)
  widgets {
    widget "myWidgetKind" {          // Kind string matched by __BeagleWidget
      component "dist/widget.js"     // Path to the ES module bundle
      title "My Widget"              // Display title for the plugin panel
      description "Short description"
    }

    // A plugin can declare multiple widgets
    widget "anotherKind" {
      component "dist/another.js"
      title "Another Widget"
      description "A second widget from the same plugin"
    }
  }

  // Compatibility metadata
  beagleterm {
    min-version "1.0.0"             // Minimum BeagleTerm version (recorded, not enforced)
  }
}
```

### Required Fields

| Field | Description |
|-------|-------------|
| `name` | Unique plugin identifier. Use kebab-case. |
| `version` | Semantic version string. |

The `widgets` block is optional and declares plugin widgets.

### Widget Fields

| Field | Required | Description |
|-------|----------|-------------|
| `component` | Yes | Relative path to the ES module JS bundle. |
| `title` | No | Human-readable widget title for the plugin panel. |
| `description` | No | Short description of the widget purpose. |

The widget kind string (first argument to the `widget` node) is the key used to match `__BeagleWidget` values from PowerShell objects.

## Widget Development

### Component Contract

Every widget component receives two props:

```typescript
interface Props {
  data: Record<string, unknown>;  // Object data from PowerShell
  api: PluginAPI;                 // Communication API provided by BeagleTerm
}
```

### Minimal Widget

```svelte
<script lang="ts">
  interface PluginAPI {
    send(type: string, payload: unknown): void;
    on(type: string, handler: (payload: unknown) => void): () => void;
    getTheme(): Record<string, string>;
    showNotification(severity: string, title: string, message: string): void;
  }

  interface Props {
    data: Record<string, unknown>;
    api: PluginAPI;
  }

  let { data, api }: Props = $props();
</script>

<div class="widget-root">
  <pre>{JSON.stringify(data, null, 2)}</pre>
</div>

<style>
  .widget-root {
    border: 1px solid var(--border-color, #333);
    border-radius: 6px;
    padding: 8px 12px;
    background-color: var(--bg-secondary, #1e1e2e);
    font-size: 0.85em;
  }
</style>
```

### Using Svelte 5 Runes

Plugins must use Svelte 5 runes for reactivity:

```svelte
<script lang="ts">
  import { onMount, onDestroy } from 'svelte';

  // ... PluginAPI and Props interfaces ...

  let { data, api }: Props = $props();

  // Derived state from data props
  const items = $derived((data.Items as string[]) ?? []);
  const count = $derived(items.length);

  // Local reactive state
  let selectedIndex = $state<number | null>(null);
  let loading = $state(false);

  // Message subscriptions
  let unsubs: (() => void)[] = [];

  onMount(() => {
    unsubs.push(api.on('itemUpdated', (payload) => {
      // Handle messages from the backend
    }));
  });

  onDestroy(() => {
    unsubs.forEach(u => u());
  });
</script>
```

### Theming

Use CSS custom properties for consistent theming. These are available as CSS variables and through `api.getTheme()`:

| CSS Variable | Theme Key | Description |
|-------------|-----------|-------------|
| `--bg-primary` | `bgPrimary` | Main background |
| `--bg-secondary` | `bgSecondary` | Card/panel background |
| `--fg-primary` | `fgPrimary` | Primary text color |
| `--fg-muted` | `fgMuted` | Muted/secondary text |
| `--border-color` | `borderColor` | Border color |
| `--accent` | `accentColor` | Accent/highlight color |

Additional CSS variables available in the host:

- `--bg-tertiary` - Tertiary background (headers, badges)
- `--bg-hover` - Hover background
- `--fg-secondary` - Secondary text
- `--accent-green` - Success/positive indicators
- `--accent-red` - Error/negative indicators
- `--accent-yellow` - Warning indicators
- `--accent-blue` - Info/link indicators
- `--font-mono` - Monospace font family

Always provide fallback values in CSS:

```css
.my-element {
  color: var(--fg-primary, #cdd6f4);
  background: var(--bg-secondary, #1e1e2e);
}
```

## PluginAPI Reference

The `api` object provides four methods for plugin-host communication.

### `api.send(type, payload)`

Send a message to the backend. Messages are automatically namespaced with `plugin:<pluginName>:` to prevent collisions with core message types.

```typescript
// Sends "plugin:my-widget:refresh" to the backend
api.send('refresh', { force: true });
```

### `api.on(type, handler)`

Subscribe to messages from the backend. Returns an unsubscribe function. Messages are namespaced the same way as `send()`.

```typescript
const unsub = api.on('dataUpdated', (payload) => {
  const { items } = payload as { items: string[] };
  // Update local state
});

// Clean up in onDestroy
onDestroy(() => unsub());
```

### `api.getTheme()`

Returns the current theme values as a plain object:

```typescript
const theme = api.getTheme();
// theme.bgPrimary, theme.fgPrimary, etc.
```

### `api.showNotification(severity, title, message)`

Display a notification toast. Severity values: `'info'`, `'warning'`, `'error'`, `'success'`.

```typescript
api.showNotification('info', 'My Plugin', 'Operation completed');
api.showNotification('error', 'My Plugin', 'Connection failed');
```

## Message Protocol

Plugin messages are namespaced to prevent collisions:

- When a plugin calls `api.send('refresh', {...})`, the actual message type is `plugin:<pluginName>:refresh`
- When a plugin calls `api.on('dataUpdated', handler)`, it listens for `plugin:<pluginName>:dataUpdated`

The backend receives messages prefixed with the plugin name and can route them accordingly. This means two different plugins can both use message type `refresh` without conflict.

### Backend Message Handling

In PowerShell, register a handler for plugin messages:

```powershell
# The backend message handler receives the full namespaced type
# plugin:my-widget:refresh -> route to your handler
```

The exact backend message routing depends on how your PowerShell module integrates with BeagleTerm's message system.

## Building

Plugins are built as ES module libraries using Vite.

### vite.config.ts

```typescript
import { defineConfig } from 'vite';
import { svelte } from '@sveltejs/vite-plugin-svelte';

export default defineConfig({
  plugins: [svelte({ compilerOptions: { css: 'injected' } })],
  build: {
    lib: {
      entry: 'src/Widget.svelte',
      formats: ['es'],
      fileName: 'widget'
    },
    outDir: 'dist',
    rollupOptions: {
      external: []
    }
  }
});
```

Key configuration:

- **`css: 'injected'`** - Injects CSS into the JS bundle so no separate CSS file is needed
- **`formats: ['es']`** - Output as ES module for dynamic `import()` by the host
- **`entry`** - Points to your main Svelte component file
- **`fileName`** - Output filename (produces `dist/widget.js`)

### Build Commands

```bash
# One-time build
pnpm run build

# Watch mode for development
pnpm run dev
```

### Multiple Widgets

If a plugin provides multiple widgets, create separate entry points:

```typescript
// vite.config.ts for multi-widget plugin
export default defineConfig({
  plugins: [svelte({ compilerOptions: { css: 'injected' } })],
  build: {
    lib: {
      entry: {
        widget: 'src/Widget.svelte',
        another: 'src/AnotherWidget.svelte'
      },
      formats: ['es']
    },
    outDir: 'dist'
  }
});
```

Then reference each in the manifest:

```kdl
widgets {
  widget "myKind" {
    component "dist/widget.js"
    title "Primary Widget"
    description "Main widget"
  }
  widget "anotherKind" {
    component "dist/another.js"
    title "Secondary Widget"
    description "Another widget"
  }
}
```

## Installing

### Manual Installation

Copy the built plugin to the plugins directory:

```bash
# Build the plugin
pnpm run build

# Copy to BeagleTerm plugins directory
mkdir -p ~/.beagleterm/plugins/my-widget
cp -r manifest.kdl dist/ ~/.beagleterm/plugins/my-widget/
```

The minimum files needed at install time are `manifest.kdl` and the `dist/` directory containing the built JS bundle. Source files are not required.

### Development Installation (Symlink)

For faster iteration, symlink the plugin directory:

```bash
ln -s "$(pwd)" ~/.beagleterm/plugins/my-widget
```

Then rebuild on changes with `pnpm run dev` (watch mode).

### Verifying Installation

After installation, restart BeagleTerm. Open Settings › Add-ons to verify the plugin appears and is on. *Rescan plugins* there finds one you added while BeagleTerm runs. If the plugin does not appear, check:

1. The plugin directory is inside `~/.beagleterm/plugins/`
2. `manifest.kdl` is present and valid
3. The `name` field in the manifest matches the directory name convention
4. BeagleTerm was restarted after installation

## Testing Locally

### Watch Mode Development

1. Create a symlink from your development directory to the plugins folder
2. Run `pnpm run dev` to start the Vite watch builder
3. Each save rebuilds `dist/widget.js`
4. Refresh BeagleTerm (or trigger the widget) to load the updated bundle

### Testing with Mock Data

Create a PowerShell function that returns test data:

```powershell
function Test-MyWidget {
    [PSCustomObject]@{
        __BeagleWidget = 'myWidgetKind'
        Items = @('item1', 'item2', 'item3')
        Count = 3
    }
}
```

Run the function in BeagleTerm to inspect the returned object. To open a widget panel, add `RepoPath = (Get-Location).Path` to the returned object while working in the repository the widget describes.

### Disabling a Plugin

Plugins can be disabled without removing them. Disabled plugins are tracked in `~/.beagleterm/plugins.kdl`:

```kdl
disabled "my-widget"
```

Use Settings › Add-ons in BeagleTerm to turn plugins on and off.

## PowerShell Integration

### Returning Widget Objects

To open a registered widget in a panel, return an object with a matching `__BeagleWidget` value and a non-empty string `RepoPath`:

```powershell
function Get-ServiceDashboard {
    [CmdletBinding()]
    param()

    [PSCustomObject]@{
        PSTypeName     = 'BeagleServiceDashboard'
        __BeagleWidget = 'myWidgetKind'
        RepoPath       = (Get-Location).Path
        Services       = @(
            @{ Name = 'web'; Status = 'running'; Port = 8080 }
            @{ Name = 'api'; Status = 'running'; Port = 3000 }
        )
    }
}
```

The `PSTypeName` is optional but recommended for PowerShell formatting and type identification. The `__BeagleWidget` value must match a widget kind declared in a loaded plugin manifest.

### Data Conventions

- Property names from PowerShell are PascalCase (e.g., `Name`, `Status`)
- Access them in Svelte with the same casing: `data.Name`, `data.Status`
- Arrays are serialized as JSON arrays
- Nested hashtables become nested objects
- Dates are serialized as ISO 8601 strings

## Best Practices

### Error Handling

- Validate `data` props defensively; use fallback values with `$derived` and `??`
- Wrap message handlers in try/catch to prevent unhandled errors
- Use `api.showNotification('error', ...)` to surface errors to the user
- BeagleTerm wraps plugins in an error boundary, but graceful degradation is preferred

### Theming

- Always use CSS custom properties with fallback values
- Test with both light and dark themes
- Avoid hardcoded colors
- Use `color-mix()` for semi-transparent overlays (matches the existing widget patterns)

### Accessibility

- Use semantic HTML (`button` for interactive elements, not `div`)
- Include `title` attributes on icon-only buttons
- Maintain visible focus indicators
- Use sufficient color contrast (do not rely solely on color for status)

### Performance

- Keep widget bundles small; avoid large dependencies
- Use `$derived` for computed values rather than recomputing in the template
- Clean up all `api.on()` subscriptions in `onDestroy`
- Avoid polling; use `api.on()` for push-based updates

### Style Conventions

Follow the same patterns used by BeagleTerm's built-in widgets:

- `font-size: 0.85em` for widget body text
- `border-radius: 6px` for outer containers, `3px` for inner elements
- `padding: 8px 12px` for standard content areas
- `gap: 6px` to `8px` for flex layouts
- `0.75em` font size for badges and labels
- `transition: background-color 0.1s` for hover effects
