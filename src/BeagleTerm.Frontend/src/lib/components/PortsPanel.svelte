<script lang="ts">
  import { portForwardStore, type ForwardEntry } from '$lib/stores/port-forward.svelte';

  let expanded = $state(false);

  const forwards = $derived(portForwardStore.forwards);
  const activeCount = $derived(portForwardStore.activeCount);

  function copy(entry: ForwardEntry) {
    if (entry.localPort === undefined) return;
    void navigator.clipboard?.writeText(`localhost:${entry.localPort}`);
  }

  function open(entry: ForwardEntry) {
    const url = portForwardStore.localUrl(entry);
    if (url) window.open(url, '_blank', 'noopener');
  }

  function portLabel(entry: ForwardEntry): string {
    return entry.serviceName ?? entry.processName ?? entry.protocol;
  }
</script>

{#if forwards.length > 0}
  <div class="ports" class:expanded data-testid="ports-panel">
    <!-- svelte-ignore a11y_no_static_element_interactions -->
    <button class="ports-pill" data-testid="ports-toggle" onclick={() => (expanded = !expanded)}>
      <span class="pill-icon">⇄</span>
      <span class="pill-label">Ports</span>
      <span class="pill-count" class:has-active={activeCount > 0}>{activeCount}/{forwards.length}</span>
    </button>

    {#if expanded}
      <div class="ports-list">
        <div class="ports-head">
          <span>Forwarded ports</span>
          <button class="x" onclick={() => (expanded = false)} title="Collapse">▾</button>
        </div>
        {#each forwards as entry (entry.sessionManagerId + ':' + entry.remotePort)}
          <div class="port-row" class:active={entry.active} data-testid="port-row" data-remote-port={entry.remotePort}>
            <div class="port-info">
              <span class="port-num">
                {#if entry.active && entry.localPort !== undefined}
                  localhost:<b>{entry.localPort}</b>
                  {#if entry.remapped}<span class="remap">→ remote :{entry.remotePort}</span>{/if}
                {:else}
                  :{entry.remotePort}
                {/if}
              </span>
              <span class="port-svc">{portLabel(entry)}{entry.processName ? ` · ${entry.processName}` : ''}</span>
            </div>
            <div class="port-actions">
              {#if entry.active}
                {#if portForwardStore.isWeb(entry)}
                  <button class="mini" onclick={() => open(entry)} title="Open in browser">Open</button>
                {/if}
                <button class="mini" onclick={() => copy(entry)} title="Copy localhost:port">Copy</button>
                <button
                  class="mini"
                  data-testid="port-stop"
                  onclick={() => portForwardStore.stopForward(entry.sessionManagerId, entry.remotePort)}
                  title="Stop forwarding">Stop</button>
              {:else}
                <button
                  class="mini primary"
                  data-testid="port-forward"
                  onclick={() => portForwardStore.startForward(entry.sessionManagerId, entry.remotePort)}
                  title="Forward this port">Forward</button>
              {/if}
            </div>
          </div>
        {/each}
      </div>
    {/if}
  </div>
{/if}

<style>
  .ports {
    position: fixed;
    left: 12px;
    bottom: 12px;
    z-index: 10040;
    font-family: var(--font-mono);
  }

  .ports-pill {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    padding: 4px 10px;
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 999px;
    color: var(--fg-muted);
    font-size: calc(var(--font-size) * 0.78);
    cursor: pointer;
    box-shadow: 0 2px 8px var(--scrim-overlay);
  }

  .ports-pill:hover {
    color: var(--fg-primary);
  }

  .pill-icon {
    color: var(--accent-blue);
  }

  .pill-count {
    padding: 0 6px;
    border-radius: 999px;
    background: var(--bg-tertiary);
    color: var(--fg-muted);
  }

  .pill-count.has-active {
    background: var(--accent-blue);
    color: var(--bg-primary);
    font-weight: 600;
  }

  .ports-list {
    position: absolute;
    left: 0;
    bottom: 36px;
    width: 320px;
    max-height: 320px;
    overflow-y: auto;
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: var(--border-radius);
    box-shadow: 0 4px 14px var(--scrim-overlay);
  }

  .ports-head {
    display: flex;
    justify-content: space-between;
    align-items: center;
    padding: 6px 10px;
    border-bottom: 1px solid var(--border-color);
    color: var(--fg-muted);
    font-size: calc(var(--font-size) * 0.72);
    text-transform: uppercase;
    letter-spacing: 0.5px;
  }

  .ports-head .x {
    background: transparent;
    border: none;
    color: var(--fg-muted);
    cursor: pointer;
  }

  .port-row {
    display: flex;
    justify-content: space-between;
    align-items: center;
    gap: 8px;
    padding: 6px 10px;
    border-bottom: 1px solid var(--border-color);
  }

  .port-row:last-child {
    border-bottom: none;
  }

  .port-info {
    display: flex;
    flex-direction: column;
    gap: 1px;
    min-width: 0;
  }

  .port-num {
    color: var(--fg-primary);
    font-size: calc(var(--font-size) * 0.8);
  }

  .remap {
    color: var(--fg-muted);
    font-size: calc(var(--font-size) * 0.7);
    margin-left: 4px;
  }

  .port-svc {
    color: var(--fg-muted);
    font-size: calc(var(--font-size) * 0.72);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .port-actions {
    display: flex;
    gap: 4px;
    flex-shrink: 0;
  }

  .mini {
    padding: 2px 8px;
    border: 1px solid var(--border-color);
    border-radius: var(--border-radius);
    background: transparent;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.72);
    cursor: pointer;
  }

  .mini:hover {
    background: var(--bg-hover, var(--bg-tertiary));
  }

  .mini.primary {
    background: var(--accent-blue);
    border-color: var(--accent-blue);
    color: var(--bg-primary);
    font-weight: 600;
  }

  .port-row.active .port-num b {
    color: var(--accent-green);
  }
</style>
