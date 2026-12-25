---
id: manifest
title: Plugin Manifest
sidebar_label: Manifest
sidebar_position: 1
---

# Plugin Manifest

Every BeagleTerm plugin requires a `manifest.kdl` file at the root of the plugin directory. The manifest declares the plugin's identity, metadata, and widget registrations using [KDL](https://kdl.dev/) (KDL Document Language).

## Manifest Structure

A manifest is a single top-level `plugin` block containing named properties and nested blocks:

```kdl
plugin {
  name "my-plugin"
  version "1.0.0"
  author "Developer Name"
  description "What this plugin does"
  license "MIT"

  widgets {
    widget "myWidgetKind" {
      component "dist/widget.js"
      title "My Widget"
      description "Displays useful information"
    }
  }

  beagleterm {
    min-version "1.0.0"
  }
}
```

## Plugin Fields

All fields are child nodes inside the `plugin` block. Each takes a single quoted string argument.

| Field | Required | Description |
|-------|----------|-------------|
| `name` | **Yes** | Unique plugin identifier (used for message routing and asset loading) |
| `version` | **Yes** | Semantic version string (e.g. `"1.0.0"`) |
| `author` | No | Plugin author name or contact |
| `description` | No | Short description of the plugin |
| `license` | No | License identifier (e.g. `"MIT"`, `"Apache-2.0"`) |

## Widget Declarations

Widgets are declared inside a `widgets` block. Each widget is a `widget` node whose first argument is the **widget kind** string (used to match the widget in the frontend registry). The widget node must have a block body with its properties.

```kdl
widgets {
  widget "widgetKind" {
    component "dist/widget.js"
    title "Widget Title"
    description "What this widget displays"
  }
}
```

### Widget Properties

| Property | Required | Description |
|----------|----------|-------------|
| `component` | **Yes** | Path to the widget's JavaScript bundle, relative to the plugin directory |
| `title` | No | Display title shown in the UI |
| `description` | No | Short description of the widget's purpose |

The widget kind string (the argument to `widget`) serves as the dictionary key in the plugin registry. It must be unique within the plugin. The frontend uses this kind to route widget render requests to the correct component.

### Multiple Widgets

A plugin can register multiple widgets:

```kdl
widgets {
  widget "containerStatus" {
    component "dist/status.js"
    title "Container Status"
    description "Shows running container status"
  }

  widget "containerLogs" {
    component "dist/logs.js"
    title "Container Logs"
    description "Live log viewer for containers"
  }
}
```

## Version Requirements

Use the `beagleterm` block to record `min-version` metadata. BeagleTerm parses and stores the value without enforcing it, so a plugin requesting a newer version still loads.

```kdl
beagleterm {
  min-version "1.0.0"
}
```

This block is optional. When omitted, no version constraint is applied.

## Example Manifests

### Minimal Plugin

Only `name` and `version` are required:

```kdl
plugin {
  name "hello-world"
  version "0.1.0"
}
```

### Docker Widget Plugin

This is the canonical example from [`examples/plugins/docker-widget/manifest.kdl`](https://github.com/standardbeagle/beagle-term/tree/main/examples/plugins/docker-widget/manifest.kdl):

```kdl
plugin {
  name "docker-container-widget"
  version "1.0.0"
  author "BeagleTerm Community"
  description "Interactive Docker container management widget with status, actions, and log viewer"
  license "MIT"

  widgets {
    widget "dockerContainer" {
      component "dist/widget.js"
      title "Docker Containers"
      description "Shows container status with start/stop/restart controls"
    }
  }

  beagleterm {
    min-version "1.0.0"
  }
}
```

## Plugin Directory Layout

Plugins are loaded from `~/.beagleterm/plugins/`. Each plugin lives in its own subdirectory:

```
~/.beagleterm/plugins/
  docker-container-widget/
    manifest.kdl
    dist/
      widget.js
```

The `PluginService` scans each subdirectory for a `manifest.kdl` file. It skips directories without a manifest silently, and logs any manifest that fails to parse to the debug log with the directory and reason.

## KDL Syntax Notes

The manifest parser supports a focused subset of KDL:

- **Nodes** with a single quoted string argument: `name "value"`
- **Nested blocks** with braces: `widgets { ... }`
- **Line comments**: `// comment`
- **Block comments**: `/* comment */` (nestable)
- **Escape sequences** in strings: `\\`, `\"`, `\n`, `\t`

Unknown nodes at any level are silently skipped, so forward-compatible fields can be added without breaking older parsers.
