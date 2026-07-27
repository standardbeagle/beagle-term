<script lang="ts">
  import type { WidgetData } from '$lib/types';
  import type { Component } from 'svelte';
  import ErrorBoundary from '$lib/components/ErrorBoundary.svelte';
  import PluginWidgetWrapper from './PluginWidgetWrapper.svelte';
  import { pluginRegistry } from '$lib/stores/plugins.svelte';

  type WidgetComponent = Component<{ data: Record<string, unknown> }>;

  /** Maps widget kind to its dynamic import function. */
  const widgetLoaders: Record<string, () => Promise<{ default: WidgetComponent }>> = {
    serverReady: () => import('./ServerReadyWidget.svelte'),
    testResult: () => import('./TestResultWidget.svelte'),
    compilationError: () => import('./CompilationErrorWidget.svelte'),
    buildResult: () => import('./BuildResultWidget.svelte'),
    stdinPrompt: () => import('./StdinPromptWidget.svelte'),
    progress: () => import('./ProgressWidget.svelte'),
    serviceStatus: () => import('./ServiceStatusWidget.svelte'),
    gitStatus: () => import('./GitStatusWidget.svelte'),
    gitDag: () => import('./GitDagWidget.svelte'),
    gitBlame: () => import('./GitBlameWidget.svelte'),
    gitBisect: () => import('./GitBisectWidget.svelte'),
    gitConflict: () => import('./GitConflictWidget.svelte'),
    apiResponse: () => import('./ApiResponseWidget.svelte'),
    dbResultGrid: () => import('./DbResultGridWidget.svelte'),
    fileGrid: () => import('./FileGridWidget.svelte'),
    processGrid: () => import('./ProcessGridWidget.svelte'),
    serviceGrid: () => import('./ServiceGridWidget.svelte'),
    networkGrid: () => import('./NetworkGridWidget.svelte'),
    codeGrid: () => import('./CodeGridWidget.svelte'),
    transferProgress: () => import('./TransferProgressWidget.svelte'),
  };

  /** Promise cache: each widget kind is imported at most once. */
  const importCache = new Map<string, Promise<WidgetComponent>>();

  /**
   * Load a widget component by kind. Returns the cached import promise
   * if already in flight or resolved, otherwise starts the dynamic import.
   */
  function loadWidget(kind: string): Promise<WidgetComponent> {
    const cached = importCache.get(kind);
    if (cached) return cached;

    const loader = widgetLoaders[kind];
    if (!loader) return Promise.reject(new Error(`Unknown widget kind: ${kind}`));

    const promise = loader().then((mod) => mod.default);
    importCache.set(kind, promise);
    return promise;
  }

  interface Props {
    widget: WidgetData;
  }

  let { widget }: Props = $props();

  const pluginWidget = $derived(pluginRegistry.getWidget(widget.kind));
  const pluginAPI = $derived(
    pluginWidget ? pluginRegistry.getPluginAPI(pluginWidget.pluginName) : null
  );

  // Trigger lazy loading when a registered plugin widget is first encountered
  $effect(() => {
    if (pluginWidget && !pluginWidget.component && !pluginWidget.loading && !pluginWidget.error) {
      pluginRegistry.loadWidgetComponent(widget.kind);
    }
  });

  /** Reactive promise/value that resolves to the widget component. */
  const widgetComponent = $derived(
    widgetLoaders[widget.kind] ? loadWidget(widget.kind) : null
  );
</script>

<ErrorBoundary>
  {#snippet fallback(error, reset)}
    <div class="widget-render-error">
      <span class="error-label">Widget render error ({widget.kind})</span>
      <pre class="error-detail">{error.message}</pre>
      <pre class="error-data">{JSON.stringify(widget.data, null, 2)}</pre>
      <button type="button" class="error-retry" onclick={reset}>Retry</button>
    </div>
  {/snippet}
  {#if widgetComponent}
    {#await widgetComponent}
      <div class="widget-loading">
        <span class="loading-spinner"></span>
        <span class="loading-label">Loading widget...</span>
      </div>
    {:then WidgetComp}
      <WidgetComp data={widget.data} />
    {:catch err}
      <div class="widget-load-error">
        <span class="error-label">Failed to load widget ({widget.kind})</span>
        <pre class="error-detail">{err.message}</pre>
      </div>
    {/await}
  {:else if pluginWidget?.component && pluginAPI}
    <PluginWidgetWrapper
      data={widget.data}
      component={pluginWidget.component}
      pluginName={pluginWidget.pluginName}
      api={pluginAPI}
    />
  {:else if pluginWidget?.loading}
    <div class="plugin-loading">
      <span class="loading-spinner"></span>
      <span class="loading-label">Loading plugin widget...</span>
    </div>
  {:else if pluginWidget?.error}
    <div class="plugin-load-error">
      <span class="error-label">Plugin load error</span>
      <pre class="error-detail">{pluginWidget.error}</pre>
    </div>
  {:else}
    <div class="unknown-widget">
      <span class="unknown-label">Widget: {widget.kind}</span>
      <pre class="unknown-data">{JSON.stringify(widget.data, null, 2)}</pre>
    </div>
  {/if}
</ErrorBoundary>

<style>
  .widget-loading {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 8px;
    font-size: 0.85em;
    color: var(--fg-muted);
  }

  .widget-load-error {
    padding: 8px;
    border: 1px solid var(--intent-error);
    border-radius: 4px;
    font-size: 0.85em;
    background-color: color-mix(in srgb, var(--intent-error) 8%, var(--bg-primary));
  }

  .widget-load-error .error-label {
    color: var(--intent-error);
    font-weight: 600;
  }

  .unknown-widget {
    padding: 8px;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    font-size: 0.85em;
    background-color: var(--bg-secondary);
  }

  .unknown-label {
    color: var(--fg-muted);
    font-style: italic;
  }

  .unknown-data {
    margin-top: 4px;
    font-size: 0.9em;
    color: var(--fg-secondary);
    max-height: 100px;
    overflow-y: auto;
    white-space: pre-wrap;
    word-break: break-all;
  }

  .plugin-loading {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 8px;
    font-size: 0.85em;
    color: var(--fg-muted);
  }

  .loading-spinner {
    width: 14px;
    height: 14px;
    border: 2px solid var(--border-color);
    border-top-color: var(--accent-color);
    border-radius: 50%;
    animation: spin 0.8s linear infinite;
  }

  @keyframes spin {
    to { transform: rotate(360deg); }
  }

  .loading-label {
    font-style: italic;
  }

  .plugin-load-error {
    padding: 8px;
    border: 1px solid var(--intent-error);
    border-radius: 4px;
    font-size: 0.85em;
    background-color: color-mix(in srgb, var(--intent-error) 8%, var(--bg-primary));
  }

  .plugin-load-error .error-label {
    color: var(--intent-error);
    font-weight: 600;
  }

  .error-detail {
    margin-top: 4px;
    font-size: 0.85em;
    color: var(--fg-muted);
    white-space: pre-wrap;
    word-break: break-all;
  }

  .widget-render-error {
    padding: 8px;
    border: 1px solid var(--intent-error);
    border-radius: 4px;
    font-size: 0.85em;
    background-color: color-mix(in srgb, var(--intent-error) 8%, var(--bg-primary));
  }

  .widget-render-error .error-label {
    color: var(--intent-error);
    font-weight: 600;
  }

  .error-data {
    margin-top: 4px;
    font-size: 0.85em;
    color: var(--fg-secondary);
    max-height: 100px;
    overflow-y: auto;
    white-space: pre-wrap;
    word-break: break-all;
  }

  .error-retry {
    margin-top: 6px;
    padding: 4px 12px;
    background-color: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-size: 0.85em;
    cursor: pointer;
    transition: all 0.15s;
  }

  .error-retry:hover {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
    border-color: var(--fg-muted);
  }
</style>
