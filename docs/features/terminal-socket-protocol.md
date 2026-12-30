---
id: terminal-socket-protocol
title: Terminal Socket Protocol (SDK)
sidebar_label: Socket Protocol
sidebar_position: 8
---

# Terminal Socket Protocol (SDK)

BeagleTerm exposes two Unix domain sockets that child processes and tools can use. Both
speak JSON-RPC 2.0, one JSON message per line, and both require an `auth` call first.

| Socket | Scope | Code | Used by |
|--------|-------|------|---------|
| Terminal socket | One per local PTY session | `src/BeagleTerm.Core/Terminal/TerminalSocket.cs` | Programs running in that terminal |
| Control socket | One per BeagleTerm app instance | `src/BeagleTerm.Core/Terminal/ControlSocket.cs` | The `bctl` CLI (`tools/bctl`) and other tools |

A third endpoint, the session-server daemon, is what `bctl op` talks to; it is not part of
this protocol.

## Environment variables

### Terminal socket (per PTY)

Set only for a `PtySession` inside the GUI process (`src/BeagleTerm/Pty/PtySession.cs`).
The app does not create one. Terminals opened by the app run on the session server and get
none of these variables:

| Variable | Description |
|----------|-------------|
| `BEAGLE_SOCKET` | Path to this session's Unix socket |
| `BEAGLE_KEY` | Authentication key |
| `BEAGLE_SESSION` | The PTY session id |

The SDK clients under `sdk/` (C, .NET, Go and the Python demo) read `BEAGLE_TERMINAL_SOCKET`
and `BEAGLE_TERMINAL_AUTH`. `PtySession` sets all five variables, with those two matching
`BEAGLE_SOCKET` and `BEAGLE_KEY`. Because session-server terminals get none of these
variables, an SDK client started in a BeagleTerm terminal does not find them and must be
given a socket and key.

### Control socket (app level)

Set by the app in its own environment once the socket is listening, and copied only into a
`PtySession` inside the GUI (`MessageRouter.cs`, `PtySession.cs`). Session-server terminals
do not get them; a program there finds the control socket through `control.json`, as
described below the table.

| Variable | Description |
|----------|-------------|
| `BEAGLE_CONTROL_SOCKET` | Path to the control socket |
| `BEAGLE_CONTROL_KEY` | Authentication key |

If the variables are absent, the control socket's address and key are also written to
`~/.local/state/beagle-term/control.json` (under `$XDG_STATE_HOME` when set; a named instance
writes `.../beagle-term/instances/<name>/control.json`, so instances never overwrite each other's).

### Session-server daemon (bctl only)

`bctl op ...` talks to the daemon directly so it works with the window closed. It reads
`BEAGLE_DAEMON_SOCKET` and `BEAGLE_DAEMON_KEY`, and otherwise the daemon's own discovery
file (`tools/bctl/daemon.go`).

## Authentication

The first request on a connection is `auth` with the key:

```json
{"jsonrpc": "2.0", "id": 1, "method": "auth", "params": {"key": "<BEAGLE_KEY>"}}
```

A successful reply is `{"authenticated": true}`. Other methods are refused until then.

## Terminal socket methods

| Method | Description |
|--------|-------------|
| `auth` | Authenticate with the session key |
| `session.info` | Returns `sessionId`, `socketPath` and `connectedClients` |
| `background.start` | Start a background process (`command`, optional `args`, `cwd`) |
| `event.publish` | Publish an event (`topic`, `data`) |
| `event.subscribe` | Subscribe to a `topic` |
| `event.unsubscribe` | Unsubscribe from a `topic` |
| `iframe.request` | Open an iframe overlay: `mode` is `srcdoc` (with `content`) or `src` (with a `url`, which must be a localhost HTTP(S) URL); optional `title` |
| `iframe.release` | Release the iframe overlay |
| `iframe.postMessage` | Send `data` to the iframe |

Messages the iframe posts back are delivered to connected clients.

## Control socket methods

| Method | Description |
|--------|-------------|
| `auth` | Authenticate with the control key |
| `exec` | Execute a PowerShell command |
| `var.get` | Read a PowerShell variable |
| `session.list` | List active sessions |
| `job.list` | List PowerShell jobs |
| `status` | Terminal status such as the working directory |
| `widget.get` | Get a widget from the screen registry |
| `send` | Send a message to the frontend |

The protocol definitions are `sdk/protocol/beagle-terminal.kdl` (terminal socket) and
`sdk/protocol/beagle-control.kdl` (control socket).

## SDKs

Client libraries live under `sdk/` (`go`, `python`, `typescript`, `dotnet`, `java`, `c`).
See each directory for its API.

## Troubleshooting

### Connection refused

```bash
# Is the socket there?
ls -la "$BEAGLE_SOCKET"            # per-PTY terminal socket
ls -la "$BEAGLE_CONTROL_SOCKET"    # app control socket
```

Terminals opened by the app are session-server terminals and get none of these variables
(`BEAGLE_SOCKET` or the control-socket variables), local or remote. Only a `PtySession`
inside the GUI sets them, and the app creates none.
