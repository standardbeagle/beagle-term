---
paths:
  - "src/BeagleTerm/App/Handlers/**"
  - "src/BeagleTerm.Frontend/src/lib/stores/**"
  - "src/BeagleTerm.Frontend/src/lib/types/**"
---

# 訊名之制

前後之訊。皆循 `domain:action`。小寫。冒號。

## 形

```
{domain}:{action}
```

- **domain**：域也。如 `pty`、`session`、`terminal`、`desktop`、`transfer`、`view`、`auth`、`git`。
- **action**：動也。如 `create`、`close`、`execute`、`data`、`error`。

## 例

| 訊 | 向 | 用 |
|-------------|-----------|---------|
| `pty:create` | 前 → 後 | 造 PTY 會話 |
| `pty:created` | 後 → 前 | PTY 已立（含 correlationId）|
| `pty:data` | 雙 | PTY 輸入輸出 |
| `pty:resize` | 前 → 後 | 調終端大小 |
| `pty:exited` | 後 → 前 | PTY 程歿 |
| `terminal:execute` | 前 → 後 | 執命 |
| `session:created` | 後 → 前 | 會話備 |
| `sessions:allClosed` | 後 → 前 | 盡閉 |

## 律

- 響應事件 — 過去時（`created`、`exited`、`closed`）。
- 請求 — 祈使（`create`、`close`、`execute`、`resize`）。
- **查詢之答 — 複數名詞**，非過去時。所答者物也。非事也。
  已行：`sm:list-processes` → `sm:processes`。`acp:list` → `acp:sessions`。
  勿改為 `acp:listed`。
- 域名短。合既有。
- 舊域可用。勿造新。

## 遺名（勿再增）

下列無 `domain:action` 形。歷史故存。新訊必循 `domain:action`。後當遷：

| 遺名 | 當改為 | Handler |
|---|---|---|
| `createSession` | `session:create` | TerminalExecutionHandler |
| `closeSession` | `session:close` | TerminalExecutionHandler |
| `closeAllSessions` | `session:closeAll` | TerminalExecutionHandler |
| `execute` | `terminal:execute` | TerminalExecutionHandler |
| `cancel` | `terminal:cancel` | TerminalExecutionHandler |
| `getEnvironment` | `environment:get` | EnvironmentHandler |
| `getHistory` | `history:get` | HistoryHandler |
| `getCompletions` | `completions:get` | TerminalExecutionHandler |
| `getChildren` | `children:get` | TerminalExecutionHandler |
| `getBackgroundOutput` | `background:getOutput` | BackgroundExecutionHandler |
| `getJobOutput` | `job:getOutput` | JobMessageHandler |
| `listBackgroundProcesses` | `background:list` | BackgroundExecutionHandler |
| `listJobs` | `job:list` | JobMessageHandler |
| `killBackgroundProcess` | `background:kill` | BackgroundExecutionHandler |
| `removeBackgroundProcess` | `background:remove` | BackgroundExecutionHandler |
| `removeJob` | `job:remove` | JobMessageHandler |
| `stopJob` | `job:stop` | JobMessageHandler |
| `backgroundExecution` | `background:execute` | BackgroundExecutionHandler |

## 死訊（發而不訂，或訂而不發）

一端有，一端無。當掃：

| 訊 | 症 |
|---|---|
| （暫無） | — |

已解諸訊：`terminal:object`（前訂已刪）、`process:state-changed`（前訂已刪）、`ai:bridgeFailed`（前訂已刪）、`copilot:closed`（後發已刪）、`sm:state-changed`（後有發，非死訊）、`slash:unknown`（前訂已添 — desktopStore toast）、`ai:localFallback`（後已添 handler — AiChatMessageHandler 強用本地 Copilot；前 CopilotChat「Run locally instead?」鈕觸之）。

## 遠程 Copilot 之訊（2026-06-15）

`copilot:create` 攜 `sessionManagerId`。後端 `AiChatMessageHandler` 依此解 `BridgeSessionContext`：
非 `local` 連則經橋 `copilot.create` RPC 跑於遠主。遠主 `copilot.*` 通知經
`BridgeSessionContext.SubscribeNotifications` 譯回前端 `copilot:*`。橋敗則後發 `copilot:bridgeFailed`
（含 `correlationId`、`provider`、`reason`）。前 CopilotChat 訂之 → 設 `bridgeFailure` → 顯本地回退鈕。
