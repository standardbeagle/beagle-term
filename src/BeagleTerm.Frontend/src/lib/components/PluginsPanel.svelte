<script lang="ts">
  import { compareNames } from '$lib/utils/formats.svelte';
  import { shouldYieldToTerminal } from '$lib/utils/terminal-focus';
  import { onMount } from 'svelte';
  import { send, on } from '$lib/stores/messages';
  import type { PluginWidgetEntry } from '$lib/plugins/types';
  import { pluginRegistry } from '$lib/stores/plugins.svelte';
  import { startPendingAttempt } from '$lib/stores/agent-attempt';

  /**
   * Silence budget for the list and refresh requests (the backend's heartbeat restarts it). They
   * were bare sends ended only by their reply, so a backend that did not answer left "Loading
   * plugins..." on screen for as long as the panel stayed open.
   */
  const LIST_SILENCE_MS = 20_000;

  interface Props {
    onClose: () => void;
  }

  let { onClose }: Props = $props();

  /** Plugin info as returned from the backend plugins:list response. */
  interface PluginInfo {
    name: string;
    version: string;
    author: string;
    description: string;
    enabled: boolean;
    license?: string;
    path?: string;
    widgets: Record<string, PluginWidgetEntry>;
  }

  // State
  let plugins = $state<PluginInfo[]>([]);
  let loading = $state(true);
  let searchQuery = $state('');
  let expandedPlugin = $state<string | null>(null);
  let operationStatus = $state<{ type: 'success' | 'error'; message: string } | null>(null);
  /** Set when the list never arrived; rendered in place of "Loading..." with a Retry. */
  let loadError = $state<string | null>(null);
  let disposeWait: (() => void) | null = null;

  function settleWait() {
    disposeWait?.();
    disposeWait = null;
  }

  /** Sends a list/refresh request with a deadline on its silence. */
  function sendWatched(type: 'plugins:list' | 'plugins:refresh') {
    settleWait();
    loadError = null;
    const correlationId = crypto.randomUUID();
    disposeWait = startPendingAttempt({
      correlationId,
      timeoutMs: LIST_SILENCE_MS,
      onSilence: () => {
        settleWait();
        loading = false;
        loadError = 'The backend did not answer with the plugin list.';
      }
    });
    send(type, { correlationId });
  }

  // Derived filtered plugins
  const filtered = $derived(
    searchQuery
      ? plugins.filter(
          (p) =>
            p.name.toLowerCase().includes(searchQuery.toLowerCase()) ||
            p.description.toLowerCase().includes(searchQuery.toLowerCase())
        )
      : plugins
  );

  const enabledCount = $derived(plugins.filter((p) => p.enabled).length);

  onMount(() => {
    const unsubList = on<{ plugins: PluginInfo[] }>('plugins:list:result', (payload) => {
      settleWait();
      loadError = null;
      plugins = payload.plugins.sort((a, b) =>
        compareNames(a.name, b.name)
      );

      // Registry registration is owned by pluginRegistry.initialize() at app startup.
      loading = false;
    });

    const unsubEnable = on<{ name: string; success: boolean; error?: string }>(
      'plugins:enable:result',
      (payload) => {
        if (payload.success) {
          const idx = plugins.findIndex((p) => p.name === payload.name);
          if (idx >= 0) {
            plugins[idx] = { ...plugins[idx], enabled: true };
            pluginRegistry.enablePlugin(payload.name);
          }
          showStatus('success', `Plugin "${payload.name}" enabled`);
        } else {
          showStatus('error', `Failed to enable "${payload.name}": ${payload.error}`);
        }
      }
    );

    const unsubDisable = on<{ name: string; success: boolean; error?: string }>(
      'plugins:disable:result',
      (payload) => {
        if (payload.success) {
          const idx = plugins.findIndex((p) => p.name === payload.name);
          if (idx >= 0) {
            plugins[idx] = { ...plugins[idx], enabled: false };
            pluginRegistry.disablePlugin(payload.name);
          }
          showStatus('success', `Plugin "${payload.name}" disabled`);
        } else {
          showStatus('error', `Failed to disable "${payload.name}": ${payload.error}`);
        }
      }
    );

    const unsubRefresh = on<{ success: boolean; error?: string }>(
      'plugins:refresh:result',
      (payload) => {
        if (payload.success) {
          sendWatched('plugins:list');
        } else {
          settleWait();
          showStatus('error', `Refresh failed: ${payload.error}`);
          loading = false;
        }
      }
    );

    // Request initial plugin list
    sendWatched('plugins:list');

    return () => {
      settleWait();
      unsubList();
      unsubEnable();
      unsubDisable();
      unsubRefresh();
    };
  });

  function showStatus(type: 'success' | 'error', message: string) {
    operationStatus = { type, message };
    setTimeout(() => {
      operationStatus = null;
    }, 4000);
  }

  function toggleExpand(name: string) {
    expandedPlugin = expandedPlugin === name ? null : name;
  }

  function togglePlugin(plugin: PluginInfo) {
    if (plugin.enabled) {
      send('plugins:disable', { name: plugin.name });
    } else {
      send('plugins:enable', { name: plugin.name });
    }
  }

  function refreshPlugins() {
    loading = true;
    sendWatched('plugins:refresh');
  }

  function widgetCount(plugin: PluginInfo): number {
    return Object.keys(plugin.widgets).length;
  }

  function handleKeydown(event: KeyboardEvent) {
    // A side panel sits beside a live terminal that can keep focus; Escape typed there is the
    // program's (vim, Claude Code), not a request to close this panel.
    if (shouldYieldToTerminal(event)) return;
    // Escape that the command bar used (a typed line, its error) is used up: one press does one thing.
    if (event.key === 'Escape' && !event.defaultPrevented) {
      onClose();
    }
  }

  function handleToggleKeydown(event: KeyboardEvent, plugin: PluginInfo) {
    if (event.key === 'Enter' || event.key === ' ') {
      event.preventDefault();
      togglePlugin(plugin);
    }
  }
</script>

<svelte:window onkeydown={handleKeydown} />

<div class="plugins-panel">
  <div class="panel-header">
    <h2>Plugins</h2>
    <div class="header-actions">
      <button type="button" class="btn-icon" onclick={refreshPlugins} title="Refresh plugins">
        ↻
      </button>
      <button data-panel-close type="button" class="btn-icon close-btn" onclick={onClose} title="Close (Esc)">
        ×
      </button>
    </div>
  </div>

  {#if operationStatus}
    <div class="status-toast" class:success={operationStatus.type === 'success'} class:error={operationStatus.type === 'error'}>
      {operationStatus.message}
    </div>
  {/if}

  <div class="filter-bar">
    <input
      type="text"
      placeholder="Filter plugins..."
      bind:value={searchQuery}
      class="filter-input"
    />
    <span class="count">{enabledCount} / {plugins.length}</span>
  </div>

  <div class="plugins-list">
    {#if loading}
      <div class="loading">Loading plugins...</div>
    {:else if loadError}
      <div class="empty" data-testid="plugins-load-error">
        {loadError}
        <button type="button" class="btn-icon" onclick={refreshPlugins} title="Retry">Retry</button>
      </div>
    {:else if filtered.length === 0}
      <div class="empty">
        {searchQuery ? 'No plugins match your filter' : 'No plugins installed'}
      </div>
    {:else}
      {#each filtered as plugin (plugin.name)}
        <div class="plugin-card" class:expanded={expandedPlugin === plugin.name} class:disabled={!plugin.enabled}>
          <button type="button" class="plugin-main" onclick={() => toggleExpand(plugin.name)}>
            <div class="plugin-info">
              <span class="plugin-name">{plugin.name}</span>
              <span class="plugin-version">v{plugin.version}</span>
              <span class="plugin-badge widget-count">{widgetCount(plugin)} widget{widgetCount(plugin) !== 1 ? 's' : ''}</span>
            </div>
            <div class="plugin-meta-row">
              <span class="plugin-author">{plugin.author || 'Unknown author'}</span>
            </div>
            <p class="plugin-desc-preview">{plugin.description || 'No description available'}</p>
          </button>
          <div
            class="toggle-switch"
            role="switch"
            tabindex="0"
            aria-checked={plugin.enabled}
            aria-label="Toggle {plugin.name}"
            onclick={(e) => { e.stopPropagation(); togglePlugin(plugin); }}
            onkeydown={(e) => handleToggleKeydown(e, plugin)}
          >
            <span class="toggle-track" class:active={plugin.enabled}>
              <span class="toggle-thumb"></span>
            </span>
          </div>
          {#if expandedPlugin === plugin.name}
            <div class="plugin-details">
              <p class="plugin-desc-full">{plugin.description || 'No description available'}</p>
              {#if plugin.license}
                <div class="detail-row">
                  <span class="detail-label">License:</span>
                  <span class="detail-value">{plugin.license}</span>
                </div>
              {/if}
              {#if Object.keys(plugin.widgets).length > 0}
                <div class="widgets-section">
                  <div class="widgets-header">Widgets</div>
                  {#each Object.entries(plugin.widgets) as [kind, widget]}
                    <div class="widget-entry">
                      <span class="widget-kind">{kind}</span>
                      <span class="widget-title">{widget.title}</span>
                      <span class="widget-desc">{widget.description}</span>
                    </div>
                  {/each}
                </div>
              {/if}
              {#if plugin.path}
                <div class="plugin-path" title={plugin.path}>{plugin.path}</div>
              {/if}
            </div>
          {/if}
        </div>
      {/each}
    {/if}
  </div>
</div>

<style>
  .plugins-panel {
    height: 100%;
    display: flex;
    flex-direction: column;
    background-color: var(--bg-secondary);
    border-left: 1px solid var(--border-color);
  }

  .panel-header {
    display: flex;
    justify-content: space-between;
    align-items: center;
    padding: var(--spacing-sm) var(--spacing-md);
    border-bottom: 1px solid var(--border-color);
    background-color: var(--bg-tertiary);
  }

  .panel-header h2 {
    margin: 0;
    font-size: 1em;
    font-weight: 600;
    color: var(--fg-primary);
  }

  .header-actions {
    display: flex;
    gap: var(--spacing-xs);
  }

  .btn-icon {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 24px;
    height: 24px;
    padding: 0;
    background: transparent;
    border: 1px solid transparent;
    border-radius: 4px;
    color: var(--fg-secondary);
    font-size: 1.1em;
    cursor: pointer;
    transition: all 0.15s;
  }

  .btn-icon:hover {
    background: var(--bg-hover);
    border-color: var(--border-color);
    color: var(--fg-primary);
  }

  .close-btn {
    font-size: 1.3em;
  }

  .status-toast {
    padding: var(--spacing-sm) var(--spacing-md);
    font-size: 0.85em;
    animation: slideIn 0.2s ease;
  }

  .status-toast.success {
    background-color: color-mix(in srgb, var(--accent-green) 20%, var(--bg-secondary));
    color: var(--accent-green);
    border-bottom: 1px solid var(--accent-green);
  }

  .status-toast.error {
    background-color: color-mix(in srgb, var(--accent-red) 20%, var(--bg-secondary));
    color: var(--accent-red);
    border-bottom: 1px solid var(--accent-red);
  }

  @keyframes slideIn {
    from {
      opacity: 0;
      transform: translateY(-10px);
    }
    to {
      opacity: 1;
      transform: translateY(0);
    }
  }

  .filter-bar {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    padding: var(--spacing-sm) var(--spacing-md);
    border-bottom: 1px solid var(--border-color);
  }

  .filter-input {
    flex: 1;
    padding: var(--spacing-xs) var(--spacing-sm);
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-primary);
    font-size: 0.9em;
  }

  .filter-input:focus {
    outline: none;
    border-color: var(--accent-blue);
  }

  .count {
    color: var(--fg-muted);
    font-size: 0.85em;
    white-space: nowrap;
  }

  .plugins-list {
    flex: 1;
    overflow-y: auto;
    padding: var(--spacing-sm);
  }

  .loading,
  .empty {
    padding: var(--spacing-lg);
    text-align: center;
    color: var(--fg-muted);
  }

  .plugin-card {
    position: relative;
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 6px;
    margin-bottom: var(--spacing-xs);
    overflow: hidden;
    transition: border-color 0.15s;
  }

  .plugin-card:hover {
    border-color: var(--fg-muted);
  }

  .plugin-card.expanded {
    border-color: var(--accent-blue);
  }

  .plugin-card.disabled {
    opacity: 0.7;
  }

  .plugin-main {
    display: block;
    width: 100%;
    padding: var(--spacing-sm);
    padding-right: 56px;
    cursor: pointer;
    background: none;
    border: none;
    text-align: left;
    font: inherit;
    color: inherit;
  }

  .plugin-main:hover {
    background-color: var(--bg-hover);
  }

  .plugin-main:focus {
    outline: none;
    background-color: var(--bg-hover);
  }

  .plugin-info {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    margin-bottom: 2px;
  }

  .plugin-name {
    font-weight: 600;
    color: var(--fg-primary);
  }

  .plugin-version {
    font-size: 0.85em;
    color: var(--fg-muted);
    font-family: var(--font-mono);
  }

  .plugin-badge {
    font-size: 0.7em;
    padding: 1px 6px;
    border-radius: 3px;
    text-transform: uppercase;
    font-weight: 600;
  }

  .plugin-badge.widget-count {
    background-color: color-mix(in srgb, var(--accent-purple) 20%, transparent);
    color: var(--accent-purple);
  }

  .plugin-meta-row {
    margin-bottom: 2px;
  }

  .plugin-author {
    font-size: 0.85em;
    color: var(--fg-muted);
  }

  .plugin-desc-preview {
    font-size: 0.85em;
    color: var(--fg-secondary);
    line-height: 1.3;
    overflow: hidden;
    text-overflow: ellipsis;
    display: -webkit-box;
    -webkit-line-clamp: 2;
    line-clamp: 2;
    -webkit-box-orient: vertical;
    margin: 0;
  }

  /* Toggle switch */
  .toggle-switch {
    position: absolute;
    top: var(--spacing-sm);
    right: var(--spacing-sm);
    cursor: pointer;
    padding: 2px;
  }

  .toggle-switch:focus {
    outline: 2px solid var(--accent-blue);
    outline-offset: 2px;
    border-radius: 10px;
  }

  .toggle-track {
    display: block;
    width: 32px;
    height: 18px;
    background-color: var(--bg-hover);
    border-radius: 9px;
    position: relative;
    transition: background-color 0.15s;
  }

  .toggle-track.active {
    background-color: var(--accent-green);
  }

  .toggle-thumb {
    position: absolute;
    top: 2px;
    left: 2px;
    width: 14px;
    height: 14px;
    background-color: var(--fg-primary);
    border-radius: 50%;
    transition: transform 0.15s;
  }

  .toggle-track.active .toggle-thumb {
    transform: translateX(14px);
  }

  /* Expanded details */
  .plugin-details {
    padding: var(--spacing-sm);
    padding-top: 0;
    border-top: 1px solid var(--border-color);
    background-color: var(--bg-secondary);
  }

  .plugin-desc-full {
    margin: var(--spacing-sm) 0;
    font-size: 0.9em;
    color: var(--fg-secondary);
    line-height: 1.4;
  }

  .detail-row {
    display: flex;
    gap: var(--spacing-sm);
    font-size: 0.85em;
    margin-bottom: var(--spacing-xs);
  }

  .detail-label {
    color: var(--fg-muted);
    font-weight: 600;
  }

  .detail-value {
    color: var(--fg-secondary);
  }

  .widgets-section {
    margin: var(--spacing-sm) 0;
  }

  .widgets-header {
    font-size: 0.8em;
    font-weight: 600;
    color: var(--fg-muted);
    text-transform: uppercase;
    letter-spacing: 0.05em;
    margin-bottom: var(--spacing-xs);
  }

  .widget-entry {
    display: flex;
    flex-direction: column;
    gap: 1px;
    padding: var(--spacing-xs) var(--spacing-sm);
    background-color: var(--bg-tertiary);
    border-radius: 4px;
    margin-bottom: var(--spacing-xs);
  }

  .widget-kind {
    font-family: var(--font-mono);
    font-size: 0.85em;
    color: var(--accent-blue);
    font-weight: 600;
  }

  .widget-title {
    font-size: 0.85em;
    color: var(--fg-primary);
  }

  .widget-desc {
    font-size: 0.8em;
    color: var(--fg-muted);
    line-height: 1.3;
  }

  .plugin-path {
    margin-top: var(--spacing-sm);
    font-size: 0.75em;
    color: var(--fg-muted);
    font-family: var(--font-mono);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
</style>
