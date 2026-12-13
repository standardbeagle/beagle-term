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
| `process:spawn` | 前 → 後 | 造 PTY／pipes 程（昔 `pty:create`，已刪）|
| `process:spawned` | 後 → 前 | 程已立（含 correlationId）|
| `pty:input` | 前 → 後 | PTY 輸入 |
| `pty:output` | 後 → 前 | PTY 輸出 |
| `process:resize` | 前 → 後 | 調終端大小（昔 `pty:resize`，已刪）|
| `pty:exited` | 後 → 前 | PTY 程歿 |
| `sm:exec` | 前 → 後 | 執命（昔 `execute`，已刪）|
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

已刪（2026-09-02，前端無發者）：`execute`、`cancel`、`getCompletions`、`getChildren`、
`pty:create`、`pty:resize`、`pty:list`、`pty:closeAll`、`session:list`、`desktop:layout-changed`、
`pipeRoute:*`、`watchRule:*`、`sm:get-env`／`sm:env`、`sm:reconcile`、`process:list`、`process:detach`、
`desktop:requestLayout`（後五者 2026-09-02 掃；daemon 側 RPC 不動）。

## 死訊（發而不訂，或訂而不發）

一端有，一端無。當掃。今無待掃者（2026-10-14 查）。
`history:recent:list`／`history:recent:add` 已刪（2026-10-14，前端與 Playwright 皆無發者；前端唯發 `history:recent`，
ProfileMessageHandler 答之。`list` 敗則答空列，與「無史」不可辨）。
`closeAllSessions` 非死訊：Playwright 治具 `resetAppState` 發之，唯試用。

已解諸訊：`terminal:object`（前訂已刪）、`process:state-changed`（前訂已刪）、`ai:bridgeFailed`（前訂已刪）、`copilot:closed`（後發已刪）、`sm:state-changed`（後有發，非死訊）、`slash:unknown`（前訂已添 — desktopStore toast）、`ai:localFallback`（已隨 Copilot SDK 刪）。

## Copilot 之訊（Copilot SDK 已刪）

`copilot:*` 諸訊與伺之 `copilot.*` 諸 RPC 皆刪。唯存一讀者：`copilot:transcript`
（→ `copilot:transcript:result`／`copilot:transcript:error`，依 `ReplyScope.ForMethod` 之例。伺 `copilot.transcript`）。
唯讀舊錄。供舊 `kind: 'copilot'` 之繫唯讀而復。勿復添 `copilot:*` 之訊 — Copilot CLI 今乃 `/acp copilot`。
