---
name: add-widget
description: Add a new rich output widget type (full stack). Use when adding new PowerShell object renderers, custom output types, or interactive data displays.
---

# 加新 Widget 類

Widget 渲 PowerShell 物為互動 Svelte 組件。加之涉後端型、PowerShell 接、前端渲 — 全棧之事。

## 步

### 一、後端：定型

於 `src/BeagleTerm.Services/` 或所屬 service：

- 型加於 service 之 `*Types.cs`。
- 轉換邏輯加於 `*Service.cs`。

### 二、後端：錄於 PowerShellHost

於 `src/BeagleTerm.Core/PowerShell/PowerShellHost.cs`：

- 加 `InjectXxxFunctions()` — 錄生此型之 PS cmdlet/函。
- 加 `TryConvertXxxObject()` — 轉 PSObject 為定型物。
- 設 `PSTypeName` 為 `"BeagleXxx"` — 前端藉此辨 widget。
- 加顯示元資以 `Update-TypeData`。為備表式之退路。

### 三、後端：錄於 ObjectKind

於 `src/BeagleTerm.Core/` 之 `ObjectKind` 枚舉加新類。

### 四、後端：錄於 OutputTypeRegistry

於 `OutputTypeRegistry` 錄型映。序列化層乃知之。

### 五、後端：補全

於 `SmartCompletionProvider` 加新 cmdlet 之 tab 補。

### 六、前端：立 widget 組件

立 `src/BeagleTerm.Frontend/src/lib/components/widgets/MyWidget.svelte`：

```svelte
<script lang="ts">
  import type { WidgetData } from '$lib/types';

  interface Props {
    data: WidgetData;
    sessionId?: string;
  }

  let { data, sessionId }: Props = $props();

  // Extract typed data from the generic widget data
  const myData = $derived(data.data as MyDataType);
</script>

<div class="my-widget">
  <!-- Render your widget -->
</div>

<style>
  .my-widget {
    /* Widget styles */
  }
</style>
```

### 七、前端：錄於 WidgetRenderer

於 `src/BeagleTerm.Frontend/src/lib/components/widgets/WidgetRenderer.svelte`：

加新類於 `widgetLoaders` 映：

```typescript
const widgetLoaders = {
  // ... existing widgets
  myWidget: () => import('./MyWidget.svelte'),
};
```

### 八、前端：加於 WidgetKind 型

於 `src/BeagleTerm.Frontend/src/lib/types/index.ts`。加新類於 `WidgetKind` 聯合型。

## 勘表

- [ ] 型定於 `*Types.cs`
- [ ] service 類含轉換
- [ ] `InjectXxxFunctions()` 於 PowerShellHost
- [ ] `TryConvertXxxObject()` 於 PowerShellHost
- [ ] PSTypeName 設為 `BeagleXxx`
- [ ] ObjectKind 枚舉更
- [ ] OutputTypeRegistry 映加
- [ ] SmartCompletionProvider 條加
- [ ] Svelte widget 組件立
- [ ] WidgetRenderer loader 錄
- [ ] WidgetKind 型更
- [ ] 單元試驗轉換邏輯
- [ ] E2E 試驗渲染

## 既有 widget 可鑑

觀此為例：
- 簡：`ProgressWidget.svelte`、`ServerReadyWidget.svelte`
- 數據格：`FileGridWidget.svelte`、`ProcessGridWidget.svelte`
- 繁互動：`GitStatusWidget.svelte`、`GitConflictWidget.svelte`
