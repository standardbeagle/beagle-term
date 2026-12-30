---
id: overview
title: API Reference Overview
sidebar_label: Overview
sidebar_position: 1
description: Overview of all BeagleTerm APIs for integrating with the terminal.
---

# API Reference

BeagleTerm exposes several APIs at different layers of the architecture.

## Message Protocol

The frontend and backend communicate over a WebSocket transport using typed JSON messages. Every message has a `type` string and optional `payload` object.

**[Message Protocol Reference](messages.md)** -- Complete list of all message types grouped by category (terminal, PTY, git, plugins, etc.), with payload shapes and direction indicators.

## Plugin API

Plugin widgets receive a `PluginAPI` instance that provides namespaced messaging, theme access, and notifications. Messages are automatically prefixed with `plugin:<name>:` to prevent collisions.

**[Plugin API Reference](plugin-api.md)** -- Method signatures, parameters, return types, and usage examples for `send()`, `on()`, `getTheme()`, and `showNotification()`.

## Control Socket Protocol

External processes (the `bctl` command line tool and other programs) communicate with BeagleTerm via a Unix domain socket using JSON-RPC 2.0. This enables any language to execute commands, read variables, and send messages to the frontend.

**[Terminal Socket Protocol](/features/terminal-socket-protocol)** -- Feature overview and usage guide.

The protocol specification is defined in [`sdk/protocol/beagle-control.kdl`](https://github.com/standardbeagle/beagle-term/blob/main/sdk/protocol/beagle-control.kdl) and includes these methods:

| Method | Description |
|--------|-------------|
| `auth` | Authenticate with the control socket key |
| `exec` | Execute a PowerShell command |
| `var.get` | Read a PowerShell variable |
| `session.list` | List active PowerShell sessions |
| `job.list` | List PowerShell jobs |
| `status` | Get terminal status (cwd, git branch, etc.) |
| `widget.get` | Get a widget by ID from the screen registry |
| `send` | Send an arbitrary message to the frontend |

Discovery: processes find the socket path via `BEAGLE_CONTROL_SOCKET` and `BEAGLE_CONTROL_KEY` environment variables, or the info file at `~/.local/state/beagle-term/control.json`.

## PowerShell Module API

Built-in PowerShell cmdlets for extending the terminal from within scripts:

Only `Send-BeaglePluginMessage` is defined, and it is available only inside the GUI's plugin PowerShell session.

```powershell
# Send a message to a frontend plugin
Send-BeaglePluginMessage -PluginName "my-plugin" -Type "data" -Payload @{ key = "value" }
```

## SDK Libraries

Clients for the terminal socket (`sdk/protocol/beagle-terminal.kdl`), which is separate from the control socket
above. Terminals the app opens do not set its variables, so a client must be given a socket and key; see
[Terminal Socket Protocol](/features/terminal-socket-protocol).

- [Go SDK](https://github.com/standardbeagle/beagle-term/tree/main/sdk/go)
- [Python SDK](https://github.com/standardbeagle/beagle-term/tree/main/sdk/python)
- [TypeScript SDK](https://github.com/standardbeagle/beagle-term/tree/main/sdk/typescript)
- [.NET SDK](https://github.com/standardbeagle/beagle-term/tree/main/sdk/dotnet)
- [Java SDK](https://github.com/standardbeagle/beagle-term/tree/main/sdk/java)
- [C/C++ SDK](https://github.com/standardbeagle/beagle-term/tree/main/sdk/c)
