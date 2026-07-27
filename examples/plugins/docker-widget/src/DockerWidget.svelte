<script lang="ts">
  import { onMount, onDestroy } from 'svelte';

  interface PluginAPI {
    send(type: string, payload: unknown): void;
    on(type: string, handler: (payload: unknown) => void): () => void;
    getTheme(): Record<string, string>;
    showNotification(severity: string, title: string, message: string): void;
  }

  interface Props {
    data: Record<string, unknown>;
    api: PluginAPI;
  }

  interface Container {
    Name: string;
    Image: string;
    Status: string;
    Ports: string;
    Created: string;
  }

  interface LogEntry {
    timestamp: string;
    message: string;
  }

  let { data, api }: Props = $props();

  const containers = $derived((data.Containers as Container[]) ?? []);
  const runningCount = $derived(containers.filter(c => c.Status === 'running').length);
  const stoppedCount = $derived(containers.filter(c => c.Status !== 'running').length);

  let expandedContainer = $state<string | null>(null);
  let containerLogs = $state<Map<string, LogEntry[]>>(new Map());
  let pendingActions = $state<Set<string>>(new Set());

  let unsubs: (() => void)[] = [];

  onMount(() => {
    unsubs.push(api.on('containerLogs', (payload) => {
      const { name, logs } = payload as { name: string; logs: LogEntry[] };
      containerLogs = new Map(containerLogs).set(name, logs);
    }));

    unsubs.push(api.on('actionComplete', (payload) => {
      const { name, action, success, error } = payload as {
        name: string; action: string; success: boolean; error?: string;
      };
      const next = new Set(pendingActions);
      next.delete(`${name}:${action}`);
      pendingActions = next;

      if (success) {
        api.showNotification('info', 'Docker', `${action} completed for ${name}`);
      } else {
        api.showNotification('error', 'Docker', error ?? `${action} failed for ${name}`);
      }
    }));
  });

  onDestroy(() => {
    unsubs.forEach(u => u());
  });

  function getStatusClass(status: string): string {
    switch (status) {
      case 'running': return 'status-running';
      case 'paused': return 'status-paused';
      default: return 'status-stopped';
    }
  }

  function isActionPending(name: string, action: string): boolean {
    return pendingActions.has(`${name}:${action}`);
  }

  function handleAction(name: string, action: 'start' | 'stop' | 'restart') {
    const next = new Set(pendingActions);
    next.add(`${name}:${action}`);
    pendingActions = next;
    api.send('containerAction', { name, action });
  }

  function toggleLogs(name: string) {
    if (expandedContainer === name) {
      expandedContainer = null;
      return;
    }
    expandedContainer = name;
    if (!containerLogs.has(name)) {
      api.send('requestLogs', { name, tail: 50 });
    }
  }
</script>

<div class="widget docker-containers">
  <div class="header">
    <span class="header-title">Docker Containers</span>
    <div class="header-badges">
      <span class="count-badge running">{runningCount} running</span>
      {#if stoppedCount > 0}
        <span class="count-badge stopped">{stoppedCount} stopped</span>
      {/if}
    </div>
  </div>

  {#if containers.length === 0}
    <div class="empty-state">No containers found</div>
  {:else}
    <div class="container-list">
      {#each containers as container (container.Name)}
        {@const statusClass = getStatusClass(container.Status)}
        <div class="container-row">
          <div class="container-info">
            <button
              type="button"
              class="container-name-btn"
              onclick={() => toggleLogs(container.Name)}
            >
              <span class="expand-chevron">
                {expandedContainer === container.Name ? '\u25BC' : '\u25B6'}
              </span>
              <span class="status-dot {statusClass}"></span>
              <span class="container-name">{container.Name}</span>
            </button>
            <span class="container-image">{container.Image}</span>
            <span class="container-status {statusClass}">{container.Status}</span>
            {#if container.Ports}
              <span class="container-ports">{container.Ports}</span>
            {/if}
            <span class="container-created">{container.Created}</span>
          </div>
          <div class="container-actions">
            {#if container.Status === 'running'}
              <button
                type="button"
                class="action-btn stop-btn"
                onclick={() => handleAction(container.Name, 'stop')}
                disabled={isActionPending(container.Name, 'stop')}
                title="Stop"
              >
                {isActionPending(container.Name, 'stop') ? '...' : 'Stop'}
              </button>
              <button
                type="button"
                class="action-btn restart-btn"
                onclick={() => handleAction(container.Name, 'restart')}
                disabled={isActionPending(container.Name, 'restart')}
                title="Restart"
              >
                {isActionPending(container.Name, 'restart') ? '...' : 'Restart'}
              </button>
            {:else}
              <button
                type="button"
                class="action-btn start-btn"
                onclick={() => handleAction(container.Name, 'start')}
                disabled={isActionPending(container.Name, 'start')}
                title="Start"
              >
                {isActionPending(container.Name, 'start') ? '...' : 'Start'}
              </button>
            {/if}
          </div>
        </div>

        {#if expandedContainer === container.Name}
          <div class="log-panel">
            <div class="log-header">
              <span class="log-title">Logs: {container.Name}</span>
              <button
                type="button"
                class="log-refresh-btn"
                onclick={() => api.send('requestLogs', { name: container.Name, tail: 50 })}
              >
                Refresh
              </button>
            </div>
            <div class="log-content">
              {#if containerLogs.has(container.Name)}
                {#each containerLogs.get(container.Name) ?? [] as entry}
                  <div class="log-line">
                    <span class="log-timestamp">{entry.timestamp}</span>
                    <span class="log-message">{entry.message}</span>
                  </div>
                {/each}
              {:else}
                <div class="log-loading">Loading logs...</div>
              {/if}
            </div>
          </div>
        {/if}
      {/each}
    </div>
  {/if}
</div>

<style>
  .docker-containers {
    border: 1px solid var(--border-color, #333);
    border-radius: 6px;
    background-color: var(--bg-secondary, #1e1e2e);
    font-size: 0.85em;
    font-family: var(--font-mono, monospace);
    overflow: hidden;
  }

  .header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: 8px 12px;
    border-bottom: 1px solid var(--border-color, #333);
  }

  .header-title {
    font-weight: 600;
    color: var(--fg-primary, #cdd6f4);
  }

  .header-badges {
    display: flex;
    gap: 6px;
  }

  .count-badge {
    font-size: 0.75em;
    padding: 1px 6px;
    border-radius: 8px;
    font-weight: 500;
  }

  .count-badge.running {
    background-color: color-mix(in srgb, var(--accent-green, #22c55e) 15%, var(--bg-tertiary, #313244));
    color: var(--accent-green, #22c55e);
  }

  .count-badge.stopped {
    background-color: color-mix(in srgb, var(--accent-red, #ef4444) 15%, var(--bg-tertiary, #313244));
    color: var(--accent-red, #ef4444);
  }

  .empty-state {
    padding: 16px;
    text-align: center;
    color: var(--fg-muted, #585b70);
    font-style: italic;
  }

  .container-list {
    display: flex;
    flex-direction: column;
  }

  .container-row {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: 6px 12px;
    border-bottom: 1px solid var(--border-color, #333);
    transition: background-color 0.1s;
  }

  .container-row:last-child {
    border-bottom: none;
  }

  .container-row:hover {
    background-color: var(--bg-hover, #2a2a3c);
  }

  .container-info {
    display: flex;
    align-items: center;
    gap: 8px;
    flex: 1;
    min-width: 0;
  }

  .container-name-btn {
    display: flex;
    align-items: center;
    gap: 6px;
    background: transparent;
    border: none;
    color: var(--fg-primary, #cdd6f4);
    font-family: var(--font-mono, monospace);
    font-size: 1em;
    cursor: pointer;
    padding: 0;
  }

  .expand-chevron {
    font-size: 0.7em;
    color: var(--fg-muted, #585b70);
    width: 1em;
    text-align: center;
  }

  .status-dot {
    width: 8px;
    height: 8px;
    border-radius: 50%;
    flex-shrink: 0;
  }

  .status-dot.status-running { background-color: var(--accent-green, #22c55e); }
  .status-dot.status-paused { background-color: var(--accent-yellow, #eab308); }
  .status-dot.status-stopped { background-color: var(--accent-red, #ef4444); }

  .container-name {
    font-weight: 600;
    white-space: nowrap;
  }

  .container-image {
    color: var(--fg-muted, #585b70);
    font-size: 0.9em;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .container-status {
    font-size: 0.75em;
    padding: 1px 6px;
    border-radius: 3px;
    font-weight: 500;
    white-space: nowrap;
  }

  .container-status.status-running {
    background-color: color-mix(in srgb, var(--accent-green, #22c55e) 15%, var(--bg-tertiary, #313244));
    color: var(--accent-green, #22c55e);
  }

  .container-status.status-paused {
    background-color: color-mix(in srgb, var(--accent-yellow, #eab308) 15%, var(--bg-tertiary, #313244));
    color: var(--accent-yellow, #eab308);
  }

  .container-status.status-stopped {
    background-color: color-mix(in srgb, var(--accent-red, #ef4444) 15%, var(--bg-tertiary, #313244));
    color: var(--accent-red, #ef4444);
  }

  .container-ports {
    font-size: 0.85em;
    color: var(--accent-blue, #3b82f6);
    white-space: nowrap;
  }

  .container-created {
    margin-left: auto;
    font-size: 0.8em;
    color: var(--fg-muted, #585b70);
    white-space: nowrap;
  }

  .container-actions {
    display: flex;
    gap: 4px;
    flex-shrink: 0;
    margin-left: 8px;
  }

  .action-btn {
    padding: 2px 8px;
    border: 1px solid var(--border-color, #333);
    border-radius: 3px;
    background: var(--bg-tertiary, #313244);
    color: var(--fg-secondary, #a6adc8);
    font-family: var(--font-mono, monospace);
    font-size: 0.8em;
    cursor: pointer;
    transition: all 0.1s;
    white-space: nowrap;
  }

  .action-btn:disabled {
    opacity: 0.4;
    cursor: not-allowed;
  }

  .start-btn:hover:not(:disabled) {
    background-color: color-mix(in srgb, var(--accent-green, #22c55e) 20%, var(--bg-tertiary, #313244));
    border-color: var(--accent-green, #22c55e);
    color: var(--accent-green, #22c55e);
  }

  .stop-btn:hover:not(:disabled) {
    background-color: color-mix(in srgb, var(--accent-red, #ef4444) 20%, var(--bg-tertiary, #313244));
    border-color: var(--accent-red, #ef4444);
    color: var(--accent-red, #ef4444);
  }

  .restart-btn:hover:not(:disabled) {
    background-color: color-mix(in srgb, var(--accent-yellow, #eab308) 20%, var(--bg-tertiary, #313244));
    border-color: var(--accent-yellow, #eab308);
    color: var(--accent-yellow, #eab308);
  }

  /* Log panel */
  .log-panel {
    border-top: 1px solid var(--border-color, #333);
    background-color: var(--bg-primary, #1e1e2e);
  }

  .log-header {
    display: flex;
    justify-content: space-between;
    align-items: center;
    padding: 4px 12px;
    background-color: var(--bg-tertiary, #313244);
    border-bottom: 1px solid var(--border-color, #333);
  }

  .log-title {
    font-weight: 500;
    font-size: 0.85em;
    color: var(--fg-primary, #cdd6f4);
  }

  .log-refresh-btn {
    padding: 1px 6px;
    background: transparent;
    border: 1px solid var(--border-color, #333);
    border-radius: 3px;
    color: var(--fg-muted, #585b70);
    font-family: var(--font-mono, monospace);
    font-size: 0.75em;
    cursor: pointer;
  }

  .log-refresh-btn:hover {
    color: var(--fg-primary, #cdd6f4);
    border-color: var(--fg-muted, #585b70);
  }

  .log-content {
    max-height: 200px;
    overflow-y: auto;
    padding: 4px 12px;
  }

  .log-line {
    display: flex;
    gap: 8px;
    line-height: 1.4;
    font-size: 0.85em;
  }

  .log-timestamp {
    color: var(--fg-muted, #585b70);
    flex-shrink: 0;
    font-size: 0.9em;
  }

  .log-message {
    color: var(--fg-secondary, #a6adc8);
    white-space: pre-wrap;
    word-break: break-all;
  }

  .log-loading {
    padding: 8px 0;
    text-align: center;
    color: var(--fg-muted, #585b70);
    font-style: italic;
    font-size: 0.85em;
  }
</style>
