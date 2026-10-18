---
paths:
  - "tests/playwright/**/*.ts"
  - "tests/BeagleTerm.Tests/**/*.cs"
---

# 多桌之試

會話相混之患。唯同時多桌試之乃顯。單桌試漏跨桌之洩。

## 律

- 凡涉會話（PTY、AI 談、PowerShell）— 必有多桌試。
- 驗桌甲之出不現於桌乙。
- 驗切去又返。態存（執史、捲位、終端容）。
- 從 `desktop-isolation.spec.ts` 之式：立次桌、兩桌俱命、驗隔。
- 單元試 — 驗 sessionId 以 correlationId 對號。非 null === null 之濫。

## E2E 式

```typescript
// Create second desktop and verify isolation
await addDesktop(page, 'local');
await runCommand(page, 'Write-Output "desktop-2-marker"');
await switchTo(page, 0);
await assertNotHasMarker(page, 'desktop-2-marker');
```

## 整合式

```typescript
// E2E: drive the app's own backend socket (tests/playwright/fixtures/database-capability.ts,
// git-capability.ts). `pty:create` no longer exists — a PTY is a daemon process, spawned with
// process:spawn in a session manager, and the reply that claims it is matched by correlationId.
const correlationId = `pty-e2e-${Date.now()}`;
const socket = (window as any).__beagleBackendSocket as WebSocket;
socket.addEventListener('message', (e) => {
  const msg = JSON.parse(e.data);
  if (msg.type === 'process:spawned' && msg.payload.correlationId === correlationId) { /* ours */ }
  if (msg.type === 'process:error'   && msg.payload.correlationId === correlationId) { /* ours */ }
});
socket.send(JSON.stringify({
  type: 'process:spawn',
  payload: { sessionManagerId, command: 'htop', cols: 80, rows: 24, correlationId },
}));
// Most specs never send this by hand: runCommand(page, 'htop') goes through sm:exec and the
// backend decides inside that request (`routePty` → `sm:exec:routed`) that it needs a PTY
// (single-source-of-truth rule).
```

```csharp
// Unit: assert a reply is matched on the request's own ids, never on null === null.
// RequestIds.From(payload) parses them once; every Reply/ReplyError echoes them (MergeInto).
var ids = RequestIds.From(payload);            // correlationId, sessionId, sessionManagerId, ...
_sender.Reply("sm:children", ids, fields);     // -> sm:children:result { ...fields, correlationId }
```
