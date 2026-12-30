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
| `process:spawn` | 前 → 後 | 造 PTY／pipes 程|
| `process:spawned` | 後 → 前 | 程已立（含 correlationId）|
| `process:input` | 前 → 後 | 程輸入 |
| `process:output` | 後 → 前 | 程輸出 |
| `process:resize` | 前 → 後 | 調終端大小|
| `process:exited` | 後 → 前 | 程歿 |
| `sm:exec` | 前 → 後 | 執命|
| `desktop:reattached` | 後 → 前 | 答 `desktop:reattach`；唯真復附時發，否則 `desktop:reattach:error` |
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
| `getEnvironment` | `environment:get` | EnvironmentHandler |
| `getHistory` | `history:get` | HistoryHandler |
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

一端有，一端無。當刪之。或補其缺端。
`closeAllSessions` 非死訊：Playwright 治具 `resetAppState` 發之，唯試用。

## Copilot 之訊

勿復添 `copilot:*` 之訊 — Copilot CLI 今乃 `/acp copilot`。
唯存一讀者：`copilot:transcript`（伺 `copilot.transcript`）。唯讀舊錄。供舊 `kind: 'copilot'` 之繫唯讀而復。
