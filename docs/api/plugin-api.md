---
id: plugin-api
title: Plugin API
sidebar_label: Plugin API
sidebar_position: 3
description: Reference for the PluginAPI interface available to plugin widget components.
---

# Plugin API

Every plugin widget component receives a `PluginAPI` instance via its props. This API provides namespaced messaging, theme access, and notification capabilities.

## Widget Props

All plugin widgets receive standardized props:

```typescript
interface WidgetProps {
  /** Arbitrary data passed to the widget from the ObjectData pipeline. */
  data: Record<string, unknown>;
  /** Namespaced API instance for this plugin. */
  api: PluginAPI;
}
```

## PluginAPI Interface

These four methods are a subset of `PluginAPI`. The interface also defines `codeIntel(target)`, `registerSearchSource(source)`, and `registerPanelKind(def)`.

```typescript
interface PluginAPI {
  send(type: string, payload: unknown): void;
  on(type: string, handler: (payload: unknown) => void): () => void;
  getTheme(): Record<string, string>;
  showNotification(severity: string, title: string, message: string): void;
}
```

### send

```typescript
send(type: string, payload: unknown): void
```

Send a message to the backend. The message type is automatically namespaced as `plugin:<pluginName>:<type>`, preventing collisions with core messages or other plugins.

On the backend, the GUI routes this message to a private PowerShell session inside the GUI process, created on the first plugin message. Scripts in that session can subscribe via `Register-EngineEvent -SourceIdentifier 'BeaglePluginMessage:<pluginName>'`. It is not the session of any tab or terminal: a script registered in a user terminal never sees the event, and on a WSL or SSH tab it does not run on that host.

**Parameters:**

| Name | Type | Description |
|------|------|-------------|
| `type` | `string` | Message type within the plugin namespace |
| `payload` | `unknown` | Arbitrary data to send |

**Example:**

```typescript
api.send('refreshContainers', { filter: 'running' });
// Sends: plugin:docker-widget:refreshContainers
```

### on

```typescript
on(type: string, handler: (payload: unknown) => void): () => void
```

Subscribe to messages from the backend within this plugin's namespace. Returns an unsubscribe function. Only messages matching `plugin:<pluginName>:<type>` are delivered.

**Parameters:**

| Name | Type | Description |
|------|------|-------------|
| `type` | `string` | Message type to listen for |
| `handler` | `(payload: unknown) => void` | Callback invoked with message payload |

**Returns:** `() => void` -- Call to unsubscribe.

**Example:**

```typescript
const unsubscribe = api.on('containerList', (payload) => {
  containers = payload as Container[];
});

// Clean up when component is destroyed
onDestroy(unsubscribe);
```

### getTheme

```typescript
getTheme(): Record<string, string>
```

Get the current terminal theme as CSS custom property values. Reads computed styles from the document root.

**Returns:** Object with the following keys:

| Key | CSS Variable | Description |
|-----|-------------|-------------|
| `bgPrimary` | `--bg-primary` | Primary background color |
| `bgSecondary` | `--bg-secondary` | Secondary background color |
| `fgPrimary` | `--fg-primary` | Primary foreground/text color |
| `fgMuted` | `--fg-muted` | Muted/secondary text color |
| `borderColor` | `--border-color` | Border color |
| `accentColor` | `--accent` | Accent/highlight color |

**Example:**

```typescript
const theme = api.getTheme();
element.style.backgroundColor = theme.bgSecondary;
element.style.color = theme.fgPrimary;
```

### showNotification

```typescript
showNotification(severity: string, title: string, message: string): void
```

Show a toast notification in the terminal UI.

**Parameters:**

| Name | Type | Description |
|------|------|-------------|
| `severity` | `string` | Severity level (e.g., `"info"`, `"warning"`, `"error"`, `"success"`) |
| `title` | `string` | Notification title |
| `message` | `string` | Notification body text |

**Example:**

```typescript
api.showNotification('success', 'Container Started', 'web-app is now running');
api.showNotification('error', 'Deploy Failed', 'Connection refused on port 8080');
```

## Plugin Manifest Types

These TypeScript types describe plugin metadata as exchanged between frontend and backend:

```typescript
interface PluginManifest {
  name: string;
  version: string;
  author: string;
  description: string;
  enabled: boolean;
  widgets: Record<string, PluginWidgetEntry>;
}

interface PluginWidgetEntry {
  /** URL path to the ES module bundle exporting the Svelte component. */
  component: string;
  title: string;
  description: string;
}
```

## Backend Integration (PowerShell)

When a plugin sends a message via `api.send()`, the backend:

1. Parses the `plugin:<name>:<type>` format
2. Validates the plugin exists and is enabled
3. Sets session variables accessible to PowerShell scripts:
   - `$__PluginName` -- The plugin name
   - `$__PluginMessageType` -- The message type
   - `$__PluginPayload` -- JSON string of the payload
   - `$__PluginMessage` -- Hashtable with `PluginName`, `Type`, `Payload`, `FullType`
4. Fires PowerShell engine events:
   - `BeaglePluginMessage` -- Generic event for all plugins
   - `BeaglePluginMessage:<pluginName>` -- Plugin-specific event

PowerShell scripts respond using the injected `Send-BeaglePluginMessage` cmdlet:

```powershell
Send-BeaglePluginMessage -PluginName 'docker-widget' -Type 'containerList' -Payload @{
    containers = @(
        @{ name = 'web-app'; status = 'running'; image = 'nginx:latest' }
    )
}
```

## Complete Widget Example

```svelte
<script lang="ts">
  import { onDestroy } from 'svelte';
  import type { WidgetProps } from '$lib/plugins/types';

  let { data, api }: WidgetProps = $props();
  let items = $state<any[]>([]);

  const unsubscribe = api.on('itemList', (payload: any) => {
    items = payload.items;
  });

  function refresh() {
    api.send('refresh', {});
  }

  onDestroy(unsubscribe);
</script>

<div style="color: {api.getTheme().fgPrimary}">
  <button onclick={refresh}>Refresh</button>
  {#each items as item}
    <div>{item.name}</div>
  {/each}
</div>
```
