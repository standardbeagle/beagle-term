---
paths:
  - "src/**/*.cs"
  - "tools/lint/*event-subscription*"
---

# 事件訂閱之律 — Event Subscription Discipline

長壽發布者之事件訂閱（`+=`）必經 `EventSubscriptionTracker`。新者不經。則 CI 敗。

## Rule

任何 `X.SomeEvent += handler`，若 `X` 為：

- 靜態單例（`WorkspaceConnectionManager.Default`）
- 跨 GUI 重連存活之服務
- 生命期長於訂閱者之長壽物件

**必須**經由 `EventSubscriptionTracker.Track(subscribe, unsubscribe)` 註冊。訂閱者 `Dispose()` 時自動反序解綁。

```csharp
// BAD — 裸 += 於單例。重連時 N 倍複製監聽者。
_connectionManager.ConnectionStateChanged += OnState;

// GOOD — 經 tracker。Dispose 自動解綁。
_tracker.Track(
    () => _connectionManager.ConnectionStateChanged += OnState,
    () => _connectionManager.ConnectionStateChanged -= OnState);
```

唯掃 `src/**/*.cs`。`tests/**` 不在其內。

## 驗

```bash
bash tools/lint/check-event-subscriptions.sh    # Windows: pwsh tools/lint/check-event-subscriptions.ps1
```

`--keys` 重生鍵表。CI 亦行此驗。敗則 PR 受阻。

## 允許表

`tools/lint/event-subscription-allowlist.txt`。其諸項乃債。非豁免。表唯減不增：

- 新訂閱用 tracker。勿添於表。
- 觸及表中之文件。就便遷至 tracker。刪其項。並減 `max-entries`。
- 已列之訂閱改其文。則就地改其鍵。

**戒**：理由若描述「訂閱者重建而發布者不變」，此非豁免之由，正是漏之徵。
