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

凡組件。`onMount` 之歸函須盡清。式見 `cleanup-on-destroy`。

## 跨桌之存

切桌則組件毀。返則重建。存於 DOM 者亡。用 store。見 `no-dom-state`。
