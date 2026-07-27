---
paths:
  - "src/BeagleTerm.Frontend/**/*.svelte"
---

# 毀則清

組件毀。資源盡清於 onMount 歸函。不清則漏。速切桌則漏積。

## 律

- 凡 `ResizeObserver`。毀時 `.disconnect()`。
- 凡 `setTimeout`。存 id。毀時 `clearTimeout`。
- 凡 `setInterval`。同上。`clearInterval`。
- 立 `destroyed` 旗。毀置真。延呼先問。`if (destroyed) return`。
- 凡 `on()` 訂。毀時 `unsub()`。
- 毀後勿新 `ResizeObserver`。勿新 `setTimeout`。

## 式

```typescript
let destroyed = false;
let timeoutId: ReturnType<typeof setTimeout> | null = null;
let observer: ResizeObserver | null = null;

onMount(() => {
  observer = new ResizeObserver(() => { if (!destroyed) handleResize(); });
  observer.observe(containerRef);

  timeoutId = setTimeout(() => {
    if (destroyed) return;
    // ...
  }, 100);

  return () => {
    destroyed = true;
    if (timeoutId !== null) clearTimeout(timeoutId);
    observer?.disconnect();
  };
});
```
