---
paths:
  - "src/BeagleTerm.Frontend/**/*.svelte"
  - "src/BeagleTerm.Frontend/**/*.ts"
  - "src/BeagleTerm.Core/**/*.cs"
  - "src/BeagleTerm/**/*.cs"
  - "src/BeagleTerm.SessionServer/**/*.cs"
---

# 真源唯一

邏輯勿前後俱備。同數同斷。一方為主。

## 律

- 命類之辨（TUI 抑 PowerShell）— 後端主之（`CommandAliasResolver`，伺於 `sm:exec` 內問之）。前端勿設平行之列。
- 會話狀 — 會話伺主之。GUI 唯渲染。勿自追蹤。
- 連接之配（SSH config 解析、host 解）— 後端主之。前端遞 URI。後端解之。
- 若前端添映後端之表集圖。止。改用後端 API。

## 式

```typescript
// BAD: Frontend duplicates backend's TUI list
const KNOWN_TUI_COMMANDS = new Set(['vim', 'htop', 'claude', ...]);

// GOOD: Let the backend decide. It runs the command, or answers `sm:exec:routed`: needs a terminal, not run.
send('sm:exec', { sessionManagerId, command, executionId, routePty: true });
```
