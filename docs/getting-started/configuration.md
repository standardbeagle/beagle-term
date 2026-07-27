---
id: configuration
title: Configuration
sidebar_position: 2
---

# Configuration

BeagleTerm uses KDL (Kurt's Data Language) for configuration files.

## Configuration File Locations

| Platform | Location |
|----------|----------|
| Windows | `%APPDATA%\BeagleTerm\config.kdl` |
| macOS | `~/Library/Application Support/BeagleTerm/config.kdl` |
| Linux | `~/.config/BeagleTerm/config.kdl` |

## Example Configuration

```kdl
// BeagleTerm Configuration
app {
    name "BeagleTerm"
    theme "dark"
    font-family "Fira Code"
    font-size 14
}

terminal {
    shell "pwsh"
    working-directory "~"
    scrollback 10000
}

widgets {
    default-widget "ServerReadyWidget"
    auto-refresh true
    refresh-interval 5000
}

notifications {
    enabled true
    sound true
    watch-rules [
        "server-ready"
        "test-complete"
        "build-failed"
    ]
}

ai {
    claude {
        enabled true
        command "claude"
        stream true
    }
    copilot {
        enabled false
        api-key "${env:GITHUB_TOKEN}"
    }
}

plugins {
    enabled true
    directory "~/.config/beagle-term/plugins"
    auto-load true
}
```

## Configuration Options

### App Settings

| Option | Type | Default | Description |
|--------|------|---------|-------------|
| `name` | string | "BeagleTerm" | Application display name |
| `theme` | string | "system" | Color theme: "light", "dark", "system" |
| `font-family` | string | "Fira Code" | Terminal font family |
| `font-size` | number | 14 | Terminal font size in pixels |
| `zoom` | number | 1.0 | UI zoom level |

### Terminal Settings

| Option | Type | Default | Description |
|--------|------|---------|-------------|
| `shell` | string | "pwsh" | Shell to launch |
| `working-directory` | string | "~" | Initial working directory |
| `scrollback` | number | 10000 | Number of lines to keep in scrollback |
| `cursor-blink` | boolean | true | Enable cursor blinking |
| `copy-on-select` | boolean | true | Auto-copy selection to clipboard |

### Widget Settings

| Option | Type | Default | Description |
|--------|------|---------|-------------|
| `default-widget` | string | varies | Widget to use for general output |
| `auto-refresh` | boolean | true | Auto-refresh widget content |
| `refresh-interval` | number | 5000 | Refresh interval in milliseconds |

### Notification Settings

| Option | Type | Default | Description |
|--------|------|---------|-------------|
| `enabled` | boolean | true | Enable notifications |
| `sound` | boolean | true | Play sound on notifications |
| `watch-rules` | list | [] | Enabled watch rule patterns |

### AI Settings

| Option | Type | Default | Description |
|--------|------|---------|-------------|
| `claude.enabled` | boolean | false | Enable Claude CLI integration |
| `claude.command` | string | "claude" | Claude CLI command |
| `claude.stream` | boolean | true | Enable streaming responses |
| `copilot.enabled` | boolean | false | Enable Copilot integration |
| `copilot.api-key` | string | env var | GitHub API token |

## Environment Variables

BeagleTerm also respects these environment variables:

| Variable | Description |
|----------|-------------|
| `BEAGLE_TERMINAL_SOCKET` | Path to Unix socket for IPC |
| `BEAGLE_TERMINAL_AUTH` | Authentication key for socket connection |
| `EDITOR` | Used for git commit messages |
| `VISUAL` | Used for git commit messages |

## Configuration Reload

After modifying the configuration file, reload with:

```powershell
# In BeagleTerm
/reload-config
```

Or restart the application.
