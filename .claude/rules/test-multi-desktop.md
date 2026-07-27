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

```csharp
// Use correlationId to prevent cross-session leaks
var correlationId = Guid.NewGuid().ToString();
send('pty:create', { correlationId, ... });
// Verify created event has matching correlationId
```
