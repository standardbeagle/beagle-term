<script lang="ts">
  /**
   * The `/acp` agent picker (D10). Keyboard first: it opens with the host's preselected agent (this project's last
   * one) highlighted, so Enter alone starts it; typing filters, Up/Down move, Esc cancels. The host decided what is
   * offered and what is preselected (`acp:agents`); this card only renders that and reports the choice.
   */
  import { filterAcpAgents, type AcpAgentMenu } from '$lib/utils/acp-command';

  interface Props {
    menu: AcpAgentMenu;
    onPick: (agentId: string) => void;
    onCancel: () => void;
  }

  let { menu, onPick, onCancel }: Props = $props();

  let query = $state('');
  let selectedId = $state<string | null>(null);
  let inputRef: HTMLInputElement | undefined = $state();

  const visible = $derived(filterAcpAgents(menu.agents, query));

  /** The highlighted row: the user's choice while it is visible, else the host's preselect, else the first. */
  const selectedIndex = $derived.by(() => {
    if (visible.length === 0) return -1;
    for (const id of [selectedId, menu.preselect]) {
      const at = id ? visible.findIndex((a) => a.id === id) : -1;
      if (at >= 0) return at;
    }
    return 0;
  });

  $effect(() => { inputRef?.focus(); });

  function move(delta: number) {
    if (visible.length === 0) return;
    const next = (selectedIndex + delta + visible.length) % visible.length;
    selectedId = visible[next].id;
  }

  function pick(id: string) {
    onPick(id);
  }

  function handleKeydown(event: KeyboardEvent) {
    // The terminal under the card must not see these keys.
    event.stopPropagation();
    switch (event.key) {
      case 'ArrowDown':
        event.preventDefault();
        move(1);
        break;
      case 'ArrowUp':
        event.preventDefault();
        move(-1);
        break;
      case 'Enter': {
        event.preventDefault();
        const agent = visible[selectedIndex];
        if (agent) pick(agent.id);
        break;
      }
      case 'Escape':
        event.preventDefault();
        onCancel();
        break;
    }
  }
</script>

<div class="picker-backdrop" onclick={onCancel} role="presentation">
  <div
    class="picker-card"
    onclick={(e) => e.stopPropagation()}
    onkeydown={handleKeydown}
    role="dialog"
    aria-modal="true"
    aria-label="Start an ACP agent"
    tabindex="-1"
    data-testid="acp-agent-picker"
  >
    <div class="picker-header">Start an agent</div>
    <input
      bind:this={inputRef}
      bind:value={query}
      class="picker-filter"
      type="text"
      placeholder="Type to filter"
      aria-label="Filter agents"
      aria-controls="acp-agent-picker-list"
      aria-activedescendant={selectedIndex >= 0 ? `acp-agent-${visible[selectedIndex].id}` : undefined}
      autocomplete="off"
      spellcheck="false"
      data-testid="acp-agent-filter"
    />
    <div class="picker-list" role="listbox" id="acp-agent-picker-list" aria-label="Agents">
      {#each visible as agent, i (agent.id)}
        <button
          type="button"
          class="picker-item"
          class:selected={i === selectedIndex}
          role="option"
          aria-selected={i === selectedIndex}
          id={`acp-agent-${agent.id}`}
          tabindex="-1"
          data-agent-id={agent.id}
          onclick={() => pick(agent.id)}
          onmouseenter={() => { selectedId = agent.id; }}
        >
          <span class="picker-line">
            <span class="picker-name">{agent.displayName}</span>
            <span class="picker-id">{agent.id}</span>
            {#if menu.lastAgentId && agent.id === menu.lastAgentId}
              <span class="picker-last" data-testid="acp-agent-last">last used here</span>
            {/if}
          </span>
          {#if agent.installHint}
            <span class="picker-hint" class:full={i === selectedIndex} title={agent.installHint}>{agent.installHint}</span>
          {/if}
        </button>
      {:else}
        <div class="picker-empty">No agent matches “{query}”. Type <code>/acp &lt;command&gt;</code> to run any ACP CLI.</div>
      {/each}
    </div>
    <div class="picker-footer">Enter start &middot; Up/Down choose &middot; type to filter &middot; Esc cancel</div>
  </div>
</div>

<style>
  .picker-backdrop {
    position: fixed;
    inset: 0;
    z-index: 100;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }

  .picker-card {
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 8px;
    width: min(560px, 90vw);
    max-height: 70vh;
    display: flex;
    flex-direction: column;
    outline: none;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }

  .picker-header {
    padding: 12px 16px 8px;
    font-size: calc(14 * var(--px));
    font-weight: 600;
    color: var(--text-primary);
  }

  .picker-filter {
    margin: 0 16px 8px;
    padding: 6px 8px;
    font: inherit;
    font-size: calc(13 * var(--px));
    color: var(--text-primary);
    background-color: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    outline: none;
  }

  .picker-filter:focus {
    border-color: var(--focus-ring);
  }

  .picker-list {
    overflow-y: auto;
    padding: 4px 0;
    border-top: 1px solid var(--border-color);
  }

  .picker-item {
    display: flex;
    flex-direction: column;
    gap: 2px;
    padding: 6px 16px;
    width: 100%;
    border: none;
    background: none;
    font: inherit;
    font-size: calc(13 * var(--px));
    cursor: pointer;
    color: var(--text-muted);
    text-align: left;
  }

  .picker-item:hover {
    background-color: var(--bg-secondary);
  }

  .picker-item.selected {
    background-color: var(--bg-tertiary);
    color: var(--text-primary);
  }

  .picker-line {
    display: flex;
    align-items: baseline;
    gap: 8px;
  }

  .picker-name {
    font-weight: 500;
  }

  .picker-id {
    font-family: var(--font-mono);
    font-size: calc(12 * var(--px));
    color: var(--text-subtle);
  }

  .picker-last {
    margin-left: auto;
    font-size: calc(11 * var(--px));
    color: var(--accent);
  }

  .picker-hint {
    font-size: calc(11 * var(--px));
    color: var(--text-subtle);
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .picker-hint.full {
    white-space: normal;
  }

  .picker-empty {
    padding: 8px 16px;
    font-size: calc(12 * var(--px));
    color: var(--text-subtle);
  }

  .picker-footer {
    padding: 8px 16px;
    font-size: calc(11 * var(--px));
    color: var(--text-subtle);
    border-top: 1px solid var(--border-color);
    text-align: center;
  }
</style>
