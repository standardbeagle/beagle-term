---
name: add-handler
description: Add a new IMessageHandler to the backend. Use when adding new message types, backend functionality, or frontend-backend communication endpoints.
paths:
  - "src/BeagleTerm/App/Handlers/**"
  - "src/BeagleTerm/App/MessageRouter*.cs"
---

# 加新 Handler

循此式。handler 居 `src/BeagleTerm/App/Handlers/`。

## 步

1. **立 handler 類** 於 `src/BeagleTerm/App/Handlers/`：

```csharp
internal sealed class MyFeatureHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    // Inject other dependencies as needed (DesktopRegistry, SessionContextManager, etc.)

    public MyFeatureHandler(MessageSender sender)
    {
        _sender = sender;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("myfeature:action", HandleAction);
        register("myfeature:query", HandleQuery);
    }

    private async Task HandleAction(JsonElement payload)
    {
        try
        {
            // Extract payload with TryGetProperty for safety
            if (!payload.TryGetProperty("sessionId", out var sessionIdEl))
            {
                _sender.SendError("Missing sessionId");
                return;
            }
            var sessionId = sessionIdEl.GetString()!;

            // Do work...

            _sender.Send("myfeature:result", new { sessionId, data = "..." });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"HandleAction failed: {ex.Message}");
            _sender.SendError($"Operation failed: {ex.Message}");
        }
    }

    private Task HandleQuery(JsonElement payload)
    {
        // Sync handlers return Task.CompletedTask
        _sender.Send("myfeature:data", new { items = Array.Empty<object>() });
        return Task.CompletedTask;
    }
}
```

2. **錄於 MessageRouter.cs** — 尋 handler 錄區。加：

```csharp
new MyFeatureHandler(_sender).Register(RegisterHandler);
```

3. **前端訊型** 於 `src/BeagleTerm.Frontend/src/lib/types/index.ts`（若需）。

4. **前端訂** 於相應 store。用 `on()`（自 `messages.ts`）。

## 律

- 勿直加 handler 邏輯於 MessageRouter.cs。必拆為 handler 類（見 `god-objects`）。
- payload 用 `TryGetProperty` 取。勿直索。
- 錯走 `_sender.SendError()` 與 `DiagnosticLog.Log()`。
- 會話範圍之操作 — 經 `ISessionContext`/`ISessionBridge`（見 `session-bridge-first`）。
- 創建之操作 — 用 correlation IDs（見 `correlation-ids`）。
- 訊名制 — `feature:action`（小寫。冒號。）

## 試

立試類於 `tests/BeagleTerm.Tests/App/`：

```csharp
public class MyFeatureHandlerTests : IDisposable
{
    private readonly RecordingTransport _transport;
    private readonly MessageSender _sender;
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes;

    public MyFeatureHandlerTests()
    {
        _transport = new RecordingTransport();
        _sender = new MessageSender(_transport, new JsonSerializerOptions());
        var handler = new MyFeatureHandler(_sender);
        _routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((type, h) => _routes[type] = h);
    }

    private Task Dispatch(string type, object payload)
    {
        var json = JsonSerializer.Serialize(payload);
        var element = JsonDocument.Parse(json).RootElement;
        return _routes[type](element);
    }

    public void Dispose() { }
}
```
