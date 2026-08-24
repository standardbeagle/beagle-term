---
paths:
  - "src/BeagleTerm.Frontend/**/*.svelte"
  - "src/BeagleTerm.Frontend/**/*.ts"
  - "src/BeagleTerm/App/Handlers/**/*.cs"
---

# 請求對答。用 correlationId

前後之間唯有廣播。無請求響應之形。故凡待答者。必先鑄 correlationId。發請求前。

null 遇 null 皆真。百物盡收。禍也。空字亦然 — `"" === ""`。故**空即無**。

## 前端：勿自鑄。用 `rpc.ts`

`$lib/stores/rpc` 為唯一之請求層。correlationId 於此鑄。期限於此守。斷線於此覺。

```typescript
import { request, tryRequest } from '$lib/stores/rpc';

// 拋 RpcError
const result = await request<FooResult>('foo:create', { name });

// 或分歧而不拋
const outcome = await tryRequest<FooResult>('foo:create', { name });
if (!outcome.ok) { show(outcome.error.message); return; }
```

答之訊名。默為 `${method}:result` 與 `${method}:error`。異者明示之：

```typescript
await tryRequest('sm:connect', { connectionKind, connectionUri }, {
  resultTypes: ['sm:connected'],
  errorTypes: ['sm:error'],
  progressTypes: ['sm:connecting'],   // 階段之報。亦為生之證
  timeoutMs: 45_000,
  signal: lifetime.signal             // 組件毀則棄
});
```

**勿於 payload 自置 correlationId。** `request` 自置之。且並發 `requestId` 二名。

## 期限量**默**。非量**久**

慢非死。固定之期限不能辨二者。而報此為彼。

冷 session 建 runspace 需十秒。舊固定期限下。此窗中所發之命皆敗 —
狀若 `ls` 全無所為。此非假想。乃已見之患。

後端於 `MessageDispatcher` 中為**每一**帶 correlationId 之訊發 `rpc:progress` 心跳
（`GuiRequestProgress`。一秒後首發。其後二秒一次）。`rpc.ts` 得之則重啟期限。
故新 RPC 無須為此作任何事 — 已在其中。

自持 pending 之處（filetree 依 path 銷請求。PTY 創建繫長流）用 `silenceDeadline()`。
勿手寫 `setTimeout`。

## 後端：用 `RequestIds`

```csharp
var ids = RequestIds.From(payload);                   // 二名皆讀。空即無
_sender.Reply(method, ids, fields);                   // → {method}:result。諸 id 自回
_sender.ReplyError(method, ids, "…");                 // → {method}:error
_sender.ReplyAs("filetree:listResult", ids, fields);  // 遺名之出口
```

**凡答必回其 id。錯之答尤須。** `profile:error` 昔為無名之廣播 —
故一刪之敗回滾。而敗者乃他人之請求。

`ids.RoutingSessionId` 取 `sessionManagerId ?? sessionId`。二名於野中相混
（`git:*`、`db:*` 呼 session-manager id 為 `sessionId`）。擇一而棄一者。
使指名其會話之請求。默跑於本地。

## 二者之別

- `correlationId` — 一請求之身。答至而亡。此文所論。
- `CorrelationTuple`（`sessionId` + `executionId`）— 一**通知**之源。有壽。
  凡 `sm:output`、`process:exited` 之屬攜之。二者勿混。

## 流：創而後續

會話之創（PTY、Claude、Copilot、ACP）非一問一答。乃一問而後長流。
先以 correlationId 繫其 `*:created`。得 sessionId 後。方以 sessionId 濾其流。
用 `matchesCorrelation(payload, id)`。勿自比。

```typescript
on('foo:output', (p) => {
  if (!ourSessionCreated || p.sessionId !== sessionId) return;  // 未繫則棄
});
```

## 已遷

`sm:connect`、`profile:*`、`history:*`、`db:*`、`file:read`/`file:write`、`sm:children`、
`sm:completions`、`pty:resolveCommand`、`git:*`。`filetree:*` 用 `silenceDeadline`。

## `git:*` — 綁於庫。非綁於焦點

`git:*` 四十七法皆經 `$lib/stores/git` 之 `GitClient`。凡呼必攜二者：

- `sessionId` — 何主。取產此物之 session。非當前之桌。
- `cwd` — 何庫。取物生時之 `RepoPath`。**非** session 之今 cwd。

`GitMessageHandler` 本受 `cwd` 為覆寫（`GetString(payload,"cwd") ?? session?.Cwd`）。此正為此設。

若綁於 session 之今 cwd：用者一 `cd`。已開之 panel 默改其庫。而標題不動。
故 `git status` → `cd ../web` → `git status` 生二 panel。非一 panel 改其意。

widget 不自擇 session。唯受 `client`。故無從綁錯。

