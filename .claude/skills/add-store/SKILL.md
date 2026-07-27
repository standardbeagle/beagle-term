---
name: add-store
description: Create a new Svelte 5 rune store. Use when adding new frontend state management, reactive data, or WebSocket-backed state.
paths:
  - "src/BeagleTerm.Frontend/src/lib/stores/**"
---

# 立新 Svelte 5 Store

全域態居 `.svelte.ts` store 檔。用 Svelte 5 runes（`$state`/`$derived`）。Store 乃單例模組。出工廠函。

## 模板

立 `src/BeagleTerm.Frontend/src/lib/stores/my-feature.svelte.ts`：

```typescript
import { flushSync } from 'svelte';
import { send, on } from '$lib/stores/messages';

function createMyFeatureStore() {
  // Reactive state
  let items = $state<Item[]>([]);
  let loading = $state(false);
  let activeId = $state<string | null>(null);

  // Derived state (auto-recomputed)
  const activeItem = $derived(items.find(i => i.id === activeId) ?? null);
  const count = $derived(items.length);

  // Track subscriptions for cleanup
  const unsubscribes: (() => void)[] = [];

  function initialize() {
    unsubscribes.push(
      on<MyResponsePayload>('myfeature:result', (payload) => {
        // CRITICAL: Use flushSync when updating state from WebSocket handlers
        // (outside Svelte's event system). Without this, DOM won't update.
        flushSync(() => {
          items = [...items, payload.item];
        });
      }),

      on<MyDataPayload>('myfeature:data', (payload) => {
        flushSync(() => {
          items = payload.items;
          loading = false;
        });
      })
    );
  }

  function create(params: CreateParams) {
    // Always use correlationId for create operations
    const correlationId = crypto.randomUUID();
    send('myfeature:create', { correlationId, ...params });

    const unsub = on<CreatedPayload>('myfeature:created', (p) => {
      if (p.correlationId !== correlationId) return;
      unsub();
      flushSync(() => {
        activeId = p.id;
      });
    });
    unsubscribes.push(unsub);
  }

  function cleanup() {
    unsubscribes.forEach(u => u());
    unsubscribes.length = 0;
  }

  return {
    // Expose state as getters (not raw signals)
    get items() { return items; },
    get activeItem() { return activeItem; },
    get count() { return count; },
    get loading() { return loading; },

    // Methods
    initialize,
    create,
    cleanup,
  };
}

export const myFeatureStore = createMyFeatureStore();
```

## 要律

1. **flushSync 必也** — WebSocket/訊呼中動態必裹。在 Svelte 事件之外。不裹則 DOM 不沖。

2. **correlationId** — 凡創建皆用。並發創多會話時。響應不洩。

3. **盡錄訂** — 陣中存之。清之。用者組件須呼 `cleanup()`。或 store 自理生滅。

4. **出為單例** — `export const myStore = createMyStore()`。用者取 `myStore.items`。getter 自為。

5. **DOM 不存態** — 勿存跨桌之態於 DOM 屬。須存者入 store（見 `no-dom-state` 律）。

## 既有 store 可鑑

- 簡：`notifications.svelte.ts`、`transfer.svelte.ts`。
- 繁（含會話）：`pty.svelte.ts`、`ai-chat.svelte.ts`。
- 核桌態：`desktop-core.svelte.ts`、`process-state.svelte.ts`。
