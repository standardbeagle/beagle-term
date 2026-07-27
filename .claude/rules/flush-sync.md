---
paths:
  - "src/BeagleTerm.Frontend/src/lib/stores/**/*.svelte.ts"
---

# WebSocket 變態。需 flushSync

WebSocket 之 `on()` 呼。在 Svelte 事件之外。信號變。不自沖 DOM。

## 律

凡 `on()` 內動 `$state`。必裹於 `flushSync()`：

```typescript
import { flushSync } from 'svelte';

on('session:created', (payload) => {
  // CORRECT: DOM updates immediately
  flushSync(() => {
    activeSessionId = payload.sessionId;
  });
});
```

不裹。則 DOM 待他事件（點、輸之類）乃動。畫面滯。似壞。

## 何時不需

- Svelte 事件內（onclick、oninput）— Svelte 自為之。
- `onMount` 歸函內。
- `$derived` — 依變自算。
