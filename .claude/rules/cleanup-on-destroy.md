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

## 界：清己之資。勿殺伺上之會話

本律唯管**此頁之資源** — observer、timer、訂閱。組件毀即清。

**伺上之會話非此類。** PTY 會話、`/acp` 之 agent、`/claude` 之談 — 皆居會話伺。越 GUI 而存。
組件之毀有二因。不可混：

- **用戶閉之**（按 X、桌被刪）→ `session.close()` 置 `closing` 為真。
  此時方發 `acp:close`。真殺之。
- **順帶之毀**（重繪、頁卸、桌切）→ `sess.closing` 為假。**勿發 close**。
  離而不殺。連線一斷。伺自 detach（見 `AgentSessionJournal`）。

見 `AcpChat.svelte` 之歸函：`if (boundSessionId && sess.closing)`。
無此判。則一次重繪即殺一運行中之 agent。此即 tmux 之反。

**戒：歸函中勿讀 `$state` 以斷。** Svelte 執 teardown 時。諸 signal 皆復為此批之前值
（Batch 之 previous）。故 `close()` 雖已置 `init` 為 null、`sessionId` 為 null。
歸函中讀 `sess.active` 猶真。讀 `sess.sessionId` 猶存。
昔判 `if (sess.sessionId && !sess.active)`。永不可達。三 chat 皆未發 `*:close`。
agent 於閉後續行。重載復開已閉之 chat。
`closing` 乃**平字段**。非 signal。故不復。`boundSessionId` 亦組件平變量。

## 式

```typescript
let destroyed = false;
let timeoutId: ReturnType<typeof setTimeout> | null = null;
let observer: ResizeObserver | null = null;

onMount(() => {
  const unsub = on('event', (p) => { if (destroyed) return; /* ... */ });

  observer = new ResizeObserver(() => { if (!destroyed) handleResize(); });
  observer.observe(containerRef);

  timeoutId = setTimeout(() => {
    if (destroyed) return;
    // ...
  }, 100);

  return () => {
    destroyed = true;
    unsub();
    if (timeoutId !== null) clearTimeout(timeoutId);
    observer?.disconnect();
  };
});
```
