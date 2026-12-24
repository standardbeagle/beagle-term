---
paths:
  - "src/**/*.cs"
  - "tools/lint/*event-subscription*"
---

# 事件訂閱之律 — Event Subscription Discipline

長壽發布者之事件訂閱（`+=`）必經 `EventSubscriptionTracker`。或明列於允許表。否則 CI 敗。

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

## Scope

本律僅約束 `src/**/*.cs`。測試文件（`tests/**`）不掃。

## Rationale

PF-3（eUuHQHeWLNxh）立 `EventSubscriptionTracker`。Fix-4（IC5uk2WGSeMz）接 `EventBridge.Dispose`。此律使新碼不再帶回此類漏。裸 `+=` 於單例乃典型病源：

- GUI 斷線重連建新 `MessageRouter`。若舊實例未解綁，事件 N 倍廣播。
- 舊監聽者持舊引用，GC 無從回收。執行史倍增。
- 症狀：重連後 UI 延遲、重複執行 ID、記憶體漸漲。

## Enforcement

### Lint script

`tools/lint/check-event-subscriptions.sh`（bash，CI 用）
`tools/lint/check-event-subscriptions.ps1`（PowerShell，Windows 開發用）

掃 `src/**/*.cs`，抓裸 `+=`。過濾含 `() =>` 之行（tracker lambda）。
未列於允許表者，exit 1。

### Allowlist

`tools/lint/event-subscription-allowlist.txt`

每行 `<path>::<normalized-subscription-text>  # rationale`。
鍵非行號。行號隨無關之編輯而漂，生偽敗與默漏；正規化之訂閱文則不隨行移。
`  #`（二空格加井號）之前為鍵。

現存 64 項。皆有其窄生命期或配對 `-=`，故今日安全。然每次觸及應遷至 tracker。

重生鍵表：`pwsh tools/lint/check-event-subscriptions.ps1 -Keys`
（或 `bash tools/lint/check-event-subscriptions.sh --keys`）

### Manual invocation

```bash
# CI / Linux / WSL
bash tools/lint/check-event-subscriptions.sh
bash tools/lint/check-event-subscriptions.sh --inventory

# Windows dev
pwsh tools/lint/check-event-subscriptions.ps1
pwsh tools/lint/check-event-subscriptions.ps1 -Inventory
```

### CI

`.github/workflows/event-subscription-lint.yml` 於 PR 及 main 推送時執行 bash 腳本。
exit 1 則 PR 受阻。

## 添新訂閱時之抉

1. **是否單例／長壽發布者？**
   - 是 → 用 tracker。完。
2. **否，但訂閱者與發布者配對（如 per-session）？**
   - 若訂閱者之 Dispose／終結事件必觸 `-=` → 可加入允許表，附一行理由。
   - 若無必然配對 → 用 tracker。

## 遷移之則（Migration policy）

允許表中諸項非豁免長存，乃存量債（debt）。

- 觸及允許表中之文件時：就便遷至 tracker。
- 每次清一項，從允許表刪之。

### 已清（Cleared）

- `NotificationService` 六項（昔標 `TODO(DESIGN-5 follow-up)`）已遷至 tracker。
- `WorkspaceMessageHandler` 二項（`WorkspaceConnectionManager.Default` 之 `Reconnected`、
  `BootstrapFailed`）已遷。此二項本不當入表：發布者乃靜態單例，訂閱又為匿名 lambda，
  無從 `-=`。其理由「handler recreated with router」實述其漏，非豁其罪。
  **戒**：理由若描述「訂閱者重建而發布者不變」，此非豁免之由，正是漏之徵。
