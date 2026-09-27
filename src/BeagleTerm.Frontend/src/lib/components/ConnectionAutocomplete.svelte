<script lang="ts">
  import { send, on } from '$lib/stores/messages';
  import { kindIcon, filterConnections, type ConnectionEntry } from '$lib/utils/connection-autocomplete';
  import { focusTrap } from '$lib/utils/focus-trap';

  type Connection = ConnectionEntry;

  interface Props {
    mode: 'empty-desktop' | 'popup';
    onSelectConnection: (connection: Connection) => void;
    onRunCommand: (command: string) => void;
    onClose: () => void;
  }

  let { mode, onSelectConnection, onRunCommand, onClose }: Props = $props();

  let connections = $state<Connection[]>([]);
  let filter = $state('');
  let selectedIndex = $state(0);
  let inputRef = $state<HTMLInputElement>();

  $effect(() => {
    const unsub = on<{ connections: Connection[] }>('connections:list:result', (payload) => {
      // Deduplicate by URI to handle SSH configs with multiple patterns for the same host
      const seen = new Set<string>();
      connections = payload.connections.filter((c) => {
        const key = c.uri ?? `${c.kind}:${c.name}`;
        return seen.size !== seen.add(key).size;
      });
    });
    send('connections:list', {});
    return unsub;
  });

  const filteredItems = $derived(filterConnections(connections, filter));

  $effect(() => {
    filter;
    selectedIndex = 0;
  });

  $effect(() => { inputRef?.focus(); });

  function handleKeydown(event: KeyboardEvent) {
    switch (event.key) {
      case 'ArrowUp':
        event.preventDefault();
        selectedIndex = Math.max(0, selectedIndex - 1);
        break;
      case 'ArrowDown':
        event.preventDefault();
        selectedIndex = Math.min(filteredItems.length - 1, selectedIndex + 1);
        break;
      case 'Enter':
        event.preventDefault();
        if (filteredItems.length > 0 && selectedIndex < filteredItems.length) {
          onSelectConnection(filteredItems[selectedIndex]);
        } else if (filter.trim()) {
          onRunCommand(filter.trim());
        }
        break;
      case 'Escape':
        event.preventDefault();
        onClose();
        break;
    }
  }
</script>

{#if mode === 'empty-desktop'}
<div class="empty-desktop">
  <div class="empty-message">
    <div class="empty-title">No active processes.</div>
    <div class="empty-subtitle">Type a command or pick a target.</div>
  </div>
  <div class="autocomplete-container">
    <input
      class="autocomplete-input"
      bind:this={inputRef}
      bind:value={filter}
      onkeydown={handleKeydown}
      placeholder="Type a command or filter connections..."
    />
    <div class="autocomplete-list">
      {#if filteredItems.length > 0}
        <div class="autocomplete-section">Connections</div>
        {#each filteredItems as item, i (item.uri ?? item.kind + ':' + item.name)}
          <button
            class="autocomplete-item"
            class:selected={i === selectedIndex}
            onclick={() => onSelectConnection(item)}
          >
            <span class="item-kind">{kindIcon(item.kind)}</span>
            <span class="item-name">{item.name}</span>
            {#if item.uri}
              <span class="item-uri">{item.uri}</span>
            {/if}
          </button>
        {/each}
      {:else if filter.trim()}
        <div class="autocomplete-hint">Press Enter to run: {filter}</div>
      {/if}
    </div>
  </div>
</div>
{:else}
<div class="popup-backdrop" onclick={onClose} onkeydown={(e) => { if (e.key === 'Escape') onClose(); }} role="presentation">
  <div class="popup-container" onclick={(e) => e.stopPropagation()} onkeydown={(e) => { e.stopPropagation(); if (e.key === 'Escape') onClose(); }} role="dialog" aria-modal="true" aria-label="Connection picker" tabindex="-1" use:focusTrap>
    <input
      class="autocomplete-input"
      bind:this={inputRef}
      bind:value={filter}
      onkeydown={handleKeydown}
      placeholder="Type a command or filter..."
    />
    <div class="autocomplete-list">
      {#each filteredItems as item, i (item.uri ?? item.kind + ':' + item.name)}
        <button
          class="autocomplete-item"
          class:selected={i === selectedIndex}
          onclick={() => onSelectConnection(item)}
        >
          <span class="item-kind">{kindIcon(item.kind)}</span>
          <span class="item-name">{item.name}</span>
          {#if item.uri}
            <span class="item-uri">{item.uri}</span>
          {/if}
        </button>
      {/each}
      {#if filteredItems.length === 0 && filter.trim()}
        <div class="autocomplete-hint">Press Enter to run: {filter}</div>
      {/if}
    </div>
  </div>
</div>
{/if}

<style>
  .empty-desktop {
    display: flex;
    flex-direction: column;
    align-items: center;
    justify-content: center;
    height: 100%;
    gap: 24px;
  }

  .empty-message {
    text-align: center;
  }

  .empty-title {
    font-size: 18px;
    color: var(--text-secondary);
    margin-bottom: 4px;
  }

  .empty-subtitle {
    font-size: 14px;
    color: var(--text-tertiary);
  }

  .autocomplete-container {
    width: 100%;
    max-width: 560px;
  }

  .autocomplete-input {
    width: 100%;
    padding: 10px 14px;
    font-size: 14px;
    background-color: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 8px;
    color: var(--text-primary);
    outline: none;
    box-sizing: border-box;
  }

  .autocomplete-input:focus {
    border-color: var(--accent);
  }

  .autocomplete-list {
    margin-top: 4px;
    background-color: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 8px;
    max-height: 300px;
    overflow-y: auto;
  }

  .autocomplete-section {
    padding: 8px 14px 4px;
    font-size: 11px;
    font-weight: 600;
    color: var(--text-tertiary);
    text-transform: uppercase;
    letter-spacing: 0.05em;
  }

  .autocomplete-item {
    display: flex;
    align-items: center;
    gap: 10px;
    padding: 8px 14px;
    width: 100%;
    border: none;
    background: none;
    cursor: pointer;
    font-size: 13px;
    color: var(--text-secondary);
    text-align: left;
  }

  .autocomplete-item:hover {
    background-color: var(--bg-tertiary);
  }

  .autocomplete-item.selected {
    background-color: var(--bg-tertiary);
    color: var(--text-primary);
  }

  .item-kind {
    font-size: 10px;
    font-weight: 700;
    color: var(--text-tertiary);
    min-width: 28px;
  }

  .item-name {
    flex: 1;
    font-weight: 500;
  }

  .item-uri {
    color: var(--text-tertiary);
    font-size: 12px;
  }

  .autocomplete-hint {
    padding: 12px 14px;
    font-size: 13px;
    color: var(--text-tertiary);
    font-style: italic;
  }

  .popup-backdrop {
    position: fixed;
    inset: 0;
    z-index: 100;
    display: flex;
    align-items: flex-end;
    justify-content: center;
    padding-bottom: 60px;
    background-color: var(--scrim-overlay);
  }

  .popup-container {
    width: 400px;
    max-width: 90vw;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }
</style>
