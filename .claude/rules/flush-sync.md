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

## 戒：試中 `flushSync(fn)` 不呼 fn

vitest 解 `svelte` 為 **server** 之build。其 `index-server.js` 出
`noop as flushSync`。故試中 `flushSync(() => { x = 1 })` **全不執**。
`x` 永不變。而瀏覽器中無恙。

一新 store 之通知因此於六試中皆不見。碼對。試盲。

**故：變在外。`flushSync()` 空呼在後。**

```typescript
// BAD — 試中此賦值永不發生
flushSync(() => { _notices = [..._notices, notice]; });

// GOOD — 二境皆對
_notices = [..._notices, notice];
flushSync();
```

既有碼多用裹形（如 `process.svelte.ts`）。其變在試中皆未覆。
若一試「不知何故」見不著 store 之變。先疑此。
（組件試可 mock：見 `overlay-manager.test.ts` 之 `vi.mock('svelte')`。）
