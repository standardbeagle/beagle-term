---
paths:
  - "src/BeagleTerm.Frontend/**/*.svelte"
  - "src/BeagleTerm.Frontend/**/*.ts"
  - "src/BeagleTerm/App/Handlers/**/*.cs"
---

# 會話創建。用 correlationId

凡會話生 — PTY、Claude、Copilot、AI 之屬 — 前端先鑄 correlationId。發創請求前。後並發生多會話時。響應不混。

## 惡式（勿為）

```typescript
// BAD: sessionId is null until the created event arrives
let sessionId: string | null = null;
send('foo:create', { ... });
on('foo:output', (p) => {
  if (p.sessionId === sessionId) { ... }  // null === null matches EVERYTHING
});
on('foo:created', (p) => { sessionId = p.sessionId; });
```

null 遇 null 皆真。百物盡收。禍也。

## 正式

```typescript
// GOOD: correlationId is known immediately, filter on it
const correlationId = crypto.randomUUID();
let ourSessionCreated = false;
send('foo:create', { correlationId, ... });
on('foo:created', (p) => {
  if (p.correlationId !== correlationId) return;  // exact match, no null risk
  sessionId = p.sessionId;
  ourSessionCreated = true;
});
on('foo:output', (p) => {
  if (!ourSessionCreated || p.sessionId !== sessionId) return;
});
```

## 施於何處
- PTY（InlinePtyTerminal、PtyTerminal）— 已用。
- Claude 談 — 已用。
- Copilot 談 — 已用。
- 新會話類型 — 從此式。
