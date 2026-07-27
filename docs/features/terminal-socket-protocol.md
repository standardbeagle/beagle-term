---
id: terminal-socket-protocol
title: Terminal Socket Protocol (SDK)
sidebar_label: Socket Protocol
sidebar_position: 8
---

# Terminal Socket Protocol (SDK)

BeagleTerm exposes a Unix domain socket API for external processes to integrate.

## Overview

The Terminal Socket Protocol (TSP) allows child processes to:

- Send structured output to BeagleTerm widgets
- Receive events from BeagleTerm
- Display rich HTML content in an iframe overlay
- Manage background processes
- Communicate via pub/sub events

## Connection

### Environment Variables

BeagleTerm sets these environment variables for child processes:

| Variable | Description |
|----------|-------------|
| `BEAGLE_TERMINAL_SOCKET` | Path to Unix socket |
| `BEAGLE_TERMINAL_AUTH` | Authentication key |
| `BEAGLE_TERMINAL_PID` | Parent process ID |
| `BEAGLE_TERMINAL_URL` | WebSocket URL (if applicable) |

### Authentication

```python
import base64

# Generate auth key
auth_key = base64.urlsafe_b64encode(
    os.urandom(32)
).decode('ascii')

# Authenticate with BeagleTerm
socket.send(json.dumps({
    "type": "auth",
    "auth": os.environ["BEAGLE_TERMINAL_AUTH"]
}).encode())
```

## Protocol

### JSON-RPC 2.0

All messages follow JSON-RPC 2.0 format:

```json
{
    "jsonrpc": "2.0",
    "id": "unique-id",
    "method": "method.name",
    "params": { ... }
}
```

### Request/Response

```typescript
// Request
{
    "jsonrpc": "2.0",
    "id": "req-123",
    "method": "widget.progress",
    "params": {
        "title": "Downloading",
        "current": 50,
        "total": 100
    }
}

// Response
{
    "jsonrpc": "2.0",
    "id": "req-123",
    "result": { "status": "ok" }
}
```

### Error

```json
{
    "jsonrpc": "2.0",
    "id": "req-123",
    "error": {
        "code": -32600,
        "message": "Invalid params",
        "data": { "field": "total" }
    }
}
```

## Methods

### Widget Methods

| Method | Description |
|--------|-------------|
| `widget.progress` | Update progress widget |
| `widget.html` | Display HTML overlay |
| `widget.close` | Close widget |
| `widget.input` | Request user input |

### Event Methods

| Method | Description |
|--------|-------------|
| `event.publish` | Publish an event |
| `event.subscribe` | Subscribe to events |
| `event.unsubscribe` | Unsubscribe from events |

### Process Methods

| Method | Description |
|--------|-------------|
| `process.start` | Start background process |
| `process.stop` | Stop background process |
| `process.list` | List running processes |

## SDK Libraries

BeagleTerm provides official SDKs for multiple languages:

### Go SDK

```go
import beagle "github.com/beagle-term/sdk-go"

client, _ := beagle.Connect(
    os.Getenv("BEAGLE_TERMINAL_SOCKET"),
    os.Getenv("BEAGLE_TERMINAL_AUTH"),
)

client.Widget().Progress(&beagle.ProgressParams{
    Title: "Downloading",
    Current: 50,
    Total: 100,
})
```

### Python SDK

```python
from beagle_term import Client

client = Client(
    socket_path=os.environ["BEAGLE_TERMINAL_SOCKET"],
    auth_key=os.environ["BEAGLE_TERMINAL_AUTH"]
)

client.widget.progress(
    title="Downloading",
    current=50,
    total=100
)
```

### TypeScript SDK

```typescript
import { Client } from '@beagle-term/sdk';

const client = new Client({
    socket: process.env.BEAGLE_TERMINAL_SOCKET,
    auth: process.env.BEAGLE_TERMINAL_AUTH
});

client.widget.progress({
    title: 'Downloading',
    current: 50,
    total: 100
});
```

### .NET SDK

```csharp
using BeagleTerm;

var client = new Client(
    socket: Environment.GetEnvironmentVariable("BEAGLE_TERMINAL_SOCKET"),
    auth: Environment.GetEnvironmentVariable("BEAGLE_TERMINAL_AUTH")
);

await client.Widget.ProgressAsync(new ProgressParams {
    Title = "Downloading",
    Current = 50,
    Total = 100
});
```

### Java SDK

```java
import dev.beagle.sdk.BeagleClient;

BeagleClient client = new BeagleClient(
    System.getenv("BEAGLE_TERMINAL_SOCKET"),
    System.getenv("BEAGLE_TERMINAL_AUTH")
);

client.widget().progress(new ProgressParams()
    .setTitle("Downloading")
    .setCurrent(50)
    .setTotal(100));
```

### C/C++ SDK

```cpp
#include <beagle/sdk.h>

beagle::Client client(
    std::getenv("BEAGLE_TERMINAL_SOCKET"),
    std::getenv("BEAGLE_TERMINAL_AUTH")
);

client.widget().progress({
    {"title", "Downloading"},
    {"current", 50},
    {"total", 100}
});
```

## Pub/Sub Events

### Publishing Events

```python
client.event.publish("build:status", {
    "status": "success",
    "duration": "2m 30s"
})
```

### Subscribing to Events

```python
def on_build_status(data):
    print(f"Build {data['status']}")

client.event.subscribe("build:status", on_build_status)
```

### Built-in Events

| Event | Description |
|-------|-------------|
| `beagle:terminal:ready` | Terminal ready |
| `beagle:widget:closed` | Widget closed |
| `beagle:user:input` | User provided input |

## Iframe Overlay

Display rich HTML content:

```python
client.widget.html(
    content="<h1>Hello!</h1><p>Custom HTML</p>",
    width=400,
    height=300,
    position="bottom-right"
)
```

## Configuration

```kdl
socket {
    enabled true
    path "~/.config/beagle-term/socket"
    auth-key-length 32
    permissions {
        allow-widget true
        allow-event true
        allow-process true
        allow-html false
    }
}
```

## Troubleshooting

### Connection Refused

```bash
# Verify BeagleTerm is running
ps aux | grep beagle-term

# Check socket exists
ls -la $BEAGLE_TERMINAL_SOCKET

# Verify authentication
echo $BEAGLE_TERMINAL_AUTH
```

### Timeout Errors

```python
# Increase timeout
client = Client(timeout=10.0)  # 10 seconds
```

### Debug Mode

```bash
# Enable debug logging
BEAGLE_TERMINAL_DEBUG=1 ./my-script
```
