---
paths:
  - "src/BeagleTerm.Frontend/**/*.svelte"
  - "src/BeagleTerm.Frontend/**/*.ts"
---

# DOM 不存態 — 跨桌不滅

切桌則 Svelte 毀組件。返則重建。凡存於 DOM 之態 — `dataset.*`、`element.style.*`、組件本地變量 — 皆亡。

## 律

- 勿存視覺態於 `element.dataset.foo`。
- 勿賴 `element.style.height = ...` 跨桌存。
- 跨桌存者。入 desktopStore — 經 `ExecutionRenderState` 或 `DesktopOverlayState`。
- 執行範圍之渲染態 — 用 `desktopStore.updateExecutionRenderState()` / `getExecutionRenderState()`。
- 覆蓋範圍之態（編輯、談、閱）— 用 `DesktopOverlayState`（居 `desktop-overlay.svelte.ts`）。

## 式

```typescript
// BAD: Lost on desktop switch
wrapperRef.dataset.shrunkHeight = h;

// GOOD: Survives desktop switch
desktopStore.updateExecutionRenderState(executionId, { shrunkHeight: h });
```
