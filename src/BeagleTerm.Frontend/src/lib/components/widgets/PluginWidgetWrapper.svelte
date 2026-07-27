<script lang="ts">
  import type { PluginAPI } from '$lib/plugins/types';
  import type { Component } from 'svelte';
  import ErrorBoundary from '$lib/components/ErrorBoundary.svelte';

  interface Props {
    data: Record<string, unknown>;
    component: Component;
    pluginName: string;
    api: PluginAPI;
  }

  let { data, component: WidgetComponent, pluginName, api }: Props = $props();
</script>

<ErrorBoundary>
  {#snippet fallback(error, reset)}
    <div class="plugin-error">
      <span class="error-label">Plugin error ({pluginName})</span>
      <pre class="error-message">{error.message}</pre>
      <button type="button" class="plugin-retry" onclick={reset}>Retry</button>
    </div>
  {/snippet}
  {#key WidgetComponent}
    <div class="plugin-widget-container">
      <WidgetComponent {data} {api} />
      <span class="plugin-badge">{pluginName}</span>
    </div>
  {/key}
</ErrorBoundary>

<style>
  .plugin-widget-container {
    position: relative;
  }

  .plugin-badge {
    position: absolute;
    top: 4px;
    right: 4px;
    font-size: 0.65em;
    padding: 1px 5px;
    border-radius: 3px;
    background-color: var(--bg-tertiary);
    color: var(--fg-muted);
    opacity: 0.6;
    pointer-events: none;
  }

  .plugin-error {
    padding: 8px;
    border: 1px solid var(--intent-error);
    border-radius: 4px;
    font-size: 0.85em;
    background-color: color-mix(in srgb, var(--intent-error) 8%, var(--bg-primary));
  }

  .error-label {
    color: var(--intent-error);
    font-weight: 600;
    font-size: 0.85em;
  }

  .error-message {
    margin-top: 4px;
    font-size: 0.85em;
    color: var(--fg-muted);
    white-space: pre-wrap;
    word-break: break-all;
  }

  .plugin-retry {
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

  .plugin-retry:hover {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
    border-color: var(--fg-muted);
  }
</style>
