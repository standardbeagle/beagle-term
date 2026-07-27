---
paths:
  - "src/BeagleTerm.Frontend/src/lib/components/**/*.svelte"
---

# Svelte 5 之式

## Props

`interface Props` 配 `$props()`：

```svelte
<script lang="ts">
  interface Props {
    filePath: string;
    onClose?: () => void;
  }
  let { filePath, onClose }: Props = $props();
</script>
```

## 態

- 可變用 `$state`。所算用 `$derived`。
- 勿用 `$:`（Svelte 4 之遺）。
- 勿用 `svelte/store` 之 writable/readable。用 runes。

## 生滅

凡組件。`onMount` 之歸函須盡清：

```svelte
<script lang="ts">
  import { onMount } from 'svelte';
  import { on } from '$lib/stores/messages';

  let destroyed = false;

  onMount(() => {
    const unsub = on('event', (p) => {
      if (destroyed) return; // Guard deferred callbacks
      // handle event
    });

    const timerId = setTimeout(() => {
      if (destroyed) return;
      // deferred work
    }, 100);

    const observer = new ResizeObserver(() => { /* ... */ });
    observer.observe(el);

    return () => {
      destroyed = true;
      unsub();
      clearTimeout(timerId);
      observer.disconnect();
    };
  });
</script>
```

## 跨桌之存

切桌則組件毀。返則重建。存於 DOM（dataset、inline style）者亡。用 store：

```typescript
// BAD: lost on desktop switch
element.dataset.height = '200';

// GOOD: survives desktop switch
desktopStore.updateExecutionRenderState(executionId, { shrunkHeight: 200 });
```
