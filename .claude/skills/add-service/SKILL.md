---
name: add-service
description: Add a new service to BeagleTerm.Services. Use when adding new backend service capabilities like database access, API integrations, or system operations.
paths:
  - "src/BeagleTerm.Services/**"
---

# 加新 Service

Service 居 `src/BeagleTerm.Services/`。供 PowerShell cmdlet 及 handler 用之域功能。

## 步

### 一、立 service 目

```
src/BeagleTerm.Services/MyDomain/
  MyDomainService.cs    # Service implementation
  MyDomainTypes.cs      # Request/response/model types
```

### 二、定型

於 `MyDomainTypes.cs`：

```csharp
namespace BeagleTerm.Services.MyDomain;

public record MyItem(string Id, string Name, Dictionary<string, object?> Properties);

// Use records for immutable data transfer objects
// Use Dictionary<string, object?> for dynamic properties that become PS object properties
```

### 三、實作 service

於 `MyDomainService.cs`：

```csharp
namespace BeagleTerm.Services.MyDomain;

public class MyDomainService
{
    // Services are typically stateless — take parameters, return results
    public async Task<List<MyItem>> GetItemsAsync(string path, CancellationToken ct = default)
    {
        // Implementation...
    }

    // For operations that need session context, accept ISessionContext
    public async Task<MyItem> CreateItemAsync(ISessionContext context, CreateParams p, CancellationToken ct = default)
    {
        // Route through session bridge for tmux-like architecture
        var result = await context.Bridge.SendAsync("mydomain.create", p, ct);
        return ParseResult(result);
    }
}
```

### 四、錄於 BeagleServices

加之於 `BeagleServices.cs`。使 PowerShellHost 與 handler 得召。

### 五、接 PowerShell（若可）

於 `PowerShellHost.cs`。加 `InjectMyDomainFunctions()`。以錄召 service 之 PS cmdlet。

### 六、接 SessionServer（若可遠）

若 service 須能遠。加 RPC 於 `src/BeagleTerm.SessionServer/`：
- 立 `MyDomainRpcHandler.cs`。循 `FileRpcHandler.cs` 之式。
- 錄於 `SessionServer.cs`。

## 約

- Service 方法 — `async Task<T>` 帶 `CancellationToken`。
- 型用 C# record。取不變。
- 動屬用 `Dictionary<string, object?>`（映 PS 物之屬）。
- 凡涉檔與程 — 經 `ISessionContext`/`ISessionBridge`。勿直呼 `File.*` 或 `Process.Start`。
- 循既有名 — `{Domain}Service.cs` + `{Domain}Types.cs`。

## 既有 service 可鑑

| Service | 用 | 繁 |
|---------|---------|------------|
| `FileSystem/` | 檔操作 | 中。可起也。|
| `Process/` | 程治 | 中 |
| `Git/` | git 操作 | 繁。功最多。|
| `Network/` | 網操作 | 中 |
| `Code/` | 碼析 | 繁 |
| `Data/` | 庫操作 | 中 |
