<script lang="ts">
  import type { WidgetData } from '$lib/types';
  import { panelKinds, type PanelArgs, type PanelClient, type PanelWidgetComponent } from '$lib/stores/widget-panel-kinds.svelte';
  import type { OnPanelData } from '$lib/utils/read-order';
  import type { Component } from 'svelte';
  import ErrorBoundary from '$lib/components/ErrorBoundary.svelte';
  import PluginWidgetWrapper from './PluginWidgetWrapper.svelte';
  import { pluginRegistry } from '$lib/stores/plugins.svelte';
  import { telemetryStore, widgetKey } from '$lib/stores/telemetry.svelte';
  import { loadWithRetry } from '$lib/utils/load-retry';

  /** A widget that only renders the payload it was handed. */
  type PlainWidget = Component<{ data: Record<string, unknown> }>;

  /**
   * Two sources rather than one loose type: the split is the contract. A plain widget can never
   * acquire a binding. A PANEL kind — registered in `widget-panel-kinds` by built-ins (git, code
   * intelligence) and plugins alike — acts on what it is bound to (staging, committing, searching
   * a project) through the panel's client, so the widget never chooses a session itself, and it
   * cannot render without one. `connected` is the panel's frozen state; `onData` hands a refreshed
   * payload back to the panel, which owns `data`.
   */
  const plainWidgetLoaders: Record<string, () => Promise<{ default: PlainWidget }>> = {
    serverReady: () => import('./ServerReadyWidget.svelte'),
    testResult: () => import('./TestResultWidget.svelte'),
    compilationError: () => import('./CompilationErrorWidget.svelte'),
    buildResult: () => import('./BuildResultWidget.svelte'),
    stdinPrompt: () => import('./StdinPromptWidget.svelte'),
    progress: () => import('./ProgressWidget.svelte'),
    serviceStatus: () => import('./ServiceStatusWidget.svelte'),
    apiResponse: () => import('./ApiResponseWidget.svelte'),
    dbResultGrid: () => import('./DbResultGridWidget.svelte'),
    fileGrid: () => import('./FileGridWidget.svelte'),
    processGrid: () => import('./ProcessGridWidget.svelte'),
    serviceGrid: () => import('./ServiceGridWidget.svelte'),
    networkGrid: () => import('./NetworkGridWidget.svelte'),
    codeGrid: () => import('./CodeGridWidget.svelte'),
    transferProgress: () => import('./TransferProgressWidget.svelte'),
  };

  /** Promise cache: each widget kind is imported at most once. (Panel kinds cache in the registry.) */
  const plainCache = new Map<string, Promise<PlainWidget>>();

  function load<T>(
    kind: string,
    loaders: Record<string, () => Promise<{ default: T }>>,
    cache: Map<string, Promise<T>>
  ): Promise<T> | null {
    const cached = cache.get(kind);
    if (cached) return cached;
    const loader = loaders[kind];
    if (!loader) return null;
    const promise = loadWithRetry(loader).then((mod) => mod.default);
    cache.set(kind, promise);
    // Forgotten, so the next widget of this kind asks again.
    promise.catch(() => cache.delete(kind));
    return promise;
  }

  interface Props {
    widget: WidgetData;
    /**
     * Repository binding, supplied when this widget is hosted in a panel. Absent for the
     * render-only hosts (background process output), where there is no repository to act on.
     */
    client?: PanelClient;
    /** False while the hosting panel is frozen: the widget must not issue or apply anything. */
    connected?: boolean;
    onData?: OnPanelData;
    onOpen?: (path: string, line?: number) => void;
    onSpawn?: (kind: string, args: PanelArgs | null) => void;
  }

  let { widget, client, connected = true, onData, onOpen, onSpawn }: Props = $props();

  const plainComponent = $derived(load(widget.kind, plainWidgetLoaders, plainCache));
  const sessionBoundComponent = $derived<Promise<PanelWidgetComponent> | null>(
    client ? panelKinds.loadComponent(widget.kind) : null
  );
  /** A panel kind rendered without a binding: it has nothing to act on, so it cannot render. */
  const unbound = $derived(!client && panelKinds.has(widget.kind));

  const pluginWidget = $derived(pluginRegistry.getWidget(widget.kind));

  // Usage statistics: which KIND rendered (from the schema's list; a plugin's own name is never sent).
  $effect(() => { telemetryStore.note(widgetKey(widget.kind, !!pluginWidget)); });
  const pluginAPI = $derived(
    pluginWidget ? pluginRegistry.getPluginAPI(pluginWidget.pluginName) : null
  );

  // Trigger lazy loading when a registered plugin widget is first encountered
  $effect(() => {
    if (pluginWidget && !pluginWidget.component && !pluginWidget.loading && !pluginWidget.error) {
      pluginRegistry.loadWidgetComponent(widget.kind);
    }
  });

</script>

<!--
  The boundary is repeated INSIDE each {#await}'s then-branch. A widget that threw while rendering
  there was not caught by the outer boundary: the block stayed on its pending branch, so a payload
  the widget could not read showed as "Loading widget..." spinning forever (Show-GitDag, while the
  daemon flattened its nodes to strings). Inside, the same throw shows the render error.
-->
{#snippet renderError(error: Error, reset: () => void)}
  <div class="widget-render-error">
    <span class="error-label">Widget render error ({widget.kind})</span>
    <pre class="error-detail">{error.message}</pre>
    <pre class="error-data">{JSON.stringify(widget.data, null, 2)}</pre>
    <button type="button" class="error-retry" onclick={reset}>Retry</button>
  </div>
{/snippet}

<ErrorBoundary>
  {#snippet fallback(error, reset)}
    <div class="widget-render-error">
      <span class="error-label">Widget render error ({widget.kind})</span>
      <pre class="error-detail">{error.message}</pre>
      <pre class="error-data">{JSON.stringify(widget.data, null, 2)}</pre>
      <button type="button" class="error-retry" onclick={reset}>Retry</button>
    </div>
  {/snippet}
  {#if sessionBoundComponent}
    {#await sessionBoundComponent}
      <div class="widget-loading">
        <span class="loading-spinner"></span>
        <span class="loading-label">Loading widget...</span>
      </div>
    {:then WidgetComp}
      <ErrorBoundary fallback={renderError}>
        <WidgetComp data={widget.data} client={client!} {connected} {onData} {onOpen} {onSpawn} />
      </ErrorBoundary>
    {:catch err}
      <div class="widget-load-error">
        <span class="error-label">Failed to load widget ({widget.kind})</span>
        <pre class="error-detail">{err.message}</pre>
      </div>
    {/await}
  {:else if plainComponent}
    {#await plainComponent}
      <div class="widget-loading">
        <span class="loading-spinner"></span>
        <span class="loading-label">Loading widget...</span>
      </div>
    {:then WidgetComp}
      <ErrorBoundary fallback={renderError}>
        <WidgetComp data={widget.data} />
      </ErrorBoundary>
    {:catch err}
      <div class="widget-load-error">
        <span class="error-label">Failed to load widget ({widget.kind})</span>
        <pre class="error-detail">{err.message}</pre>
      </div>
    {/await}
  {:else if unbound}
    <!-- A repository view with no repository. Rendering the payload alone would look like a
         working panel that silently does nothing when clicked. -->
    <div class="unbound-widget">
      <span class="unknown-label">{widget.kind} needs a repository or project — open it as a panel.</span>
    </div>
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
    border-top-color: var(--accent);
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
