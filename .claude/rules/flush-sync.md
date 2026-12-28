---
paths:
  - "src/BeagleTerm.Frontend/src/lib/stores/**/*.svelte.ts"
---

# WebSocket 變態。需 flushSync

WebSocket 之 `on()` 呼。在 Svelte 事件之外。信號變。不自沖 DOM。

## 律

凡 `on()` 內動 `$state`。先變。後空呼 `flushSync()`：

```typescript
import { flushSync } from 'svelte';

on('session:created', (payload) => {
  activeSessionId = payload.sessionId;
  flushSync(); // DOM updates now
});
```

若不沖。則 DOM 待他事件（點、輸之類）乃動。畫面滯。似壞。

## 何時不需

- Svelte 事件內（onclick、oninput）— Svelte 自為之。
- `onMount` 歸函內。
- `$derived` — 依變自算。

## 戒：勿裹變於 `flushSync(fn)`

vitest 解 `svelte` 為 **server** 之 build。其 `flushSync` 乃 noop。不呼 fn。
故裹中之變。試中永不生。瀏覽器中無恙。碼對而試盲。

若一試「不知何故」見不著 store 之變。先疑此。
（組件試可 mock：見 `overlay-manager.test.ts` 之 `vi.mock('svelte')`。）
