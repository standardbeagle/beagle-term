<!-- The completions above (or below) the entry, and the previous ones until the next reply lands. -->
<script lang="ts">
  import { groupCompletions } from '$lib/utils/completion-groups';
  import type { Completions } from './completions.svelte';
  import type { BarLayout } from './bar-layout.svelte';

  let { list, layout, onPick }: { list: Completions; layout: BarLayout; onPick: (index: number) => void } = $props();

  function getCompletionIcon(resultType: string): string {
    switch (resultType) {
      case 'command': return '⌘';
      case 'providerItem': return '📄';
      case 'providerContainer': return '📁';
      case 'property': return '◇';
      case 'method': return 'ƒ';
      case 'parameterName': return '-';
      case 'parameterValue': return '=';
      case 'variable': return '$';
      case 'namespace': return '::';
      case 'type': return '◊';
      case 'keyword': return '⟡';
      case 'pipelineFilter': return '{?}';
      case 'pipelineProperty': return '.P';
      case 'pipelineSort': return '↕';
      case 'pipelineForEach': return '{%}';
      case 'history': return '↺';
      default: return '·';
    }
  }
</script>

{#if (list.showDropdown && list.completions.length > 1) || list.ghostCompletions.length > 1}
  {@const live = list.showDropdown && list.completions.length > 1}
  {@const grouped = groupCompletions(live ? list.completions : list.ghostCompletions)}
  <div
    class="completion-dropdown"
    class:ghost={!live}
    aria-busy={!live}
    class:placement-below={layout.dropdownPlacement === 'below'}
    style:max-height="{layout.dropdownMaxHeight}px"
    role="listbox"
  >
    {#if grouped.frecencyGroup}
      <div class="completion-group-header" data-testid="completion-frecency-header">
        <span class="group-type-badge frecency-badge">★</span>
        <span class="group-label">frequent places</span>
      </div>
      {#each grouped.frecencyGroup.items as { item, globalIndex }}
        <button
          type="button"
          class="completion-item frecency-completion"
          class:selected={globalIndex === list.selectedIndex}
          role="option"
          aria-selected={globalIndex === list.selectedIndex}
          title={item.toolTip || ''}
          data-testid="completion-frecency-item"
          onclick={() => onPick(globalIndex)}
          onmouseenter={() => { list.selectedIndex = globalIndex; list.updatePhantomText(); }}
        >
          <span class="completion-icon">★</span>
          <span class="completion-text">{item.listItemText}</span>
          <span class="completion-type">frecent</span>
        </button>
      {/each}
      {#if grouped.smartGroup || grouped.historyGroup || grouped.nativeItems.length > 0}
        <div class="completion-separator"></div>
      {/if}
    {/if}
    {#if grouped.smartGroup}
      <div class="completion-group-header">
        <span class="group-type-badge">{grouped.smartGroup.typeName}</span>
        <span class="group-label">{grouped.smartGroup.kindLabel}</span>
      </div>
      {#each grouped.smartGroup.items as { item, globalIndex }}
        <button
          type="button"
          class="completion-item smart-completion"
          class:selected={globalIndex === list.selectedIndex}
          role="option"
          aria-selected={globalIndex === list.selectedIndex}
          title={item.toolTip || ''}
          onclick={() => onPick(globalIndex)}
          onmouseenter={() => { list.selectedIndex = globalIndex; list.updatePhantomText(); }}
        >
          <span class="completion-icon smart-icon">{getCompletionIcon(item.resultType)}</span>
          <span class="completion-text">{item.listItemText}</span>
          <span class="completion-type">{item.sourceTypeName || item.resultType}</span>
        </button>
      {/each}
      {#if grouped.historyGroup || grouped.nativeItems.length > 0}
        <div class="completion-separator"></div>
      {/if}
    {/if}
    {#if grouped.historyGroup}
      <div class="completion-group-header">
        <span class="group-type-badge history-badge">↺</span>
        <span class="group-label">history</span>
      </div>
      {#each grouped.historyGroup.items as { item, globalIndex }}
        <button
          type="button"
          class="completion-item history-completion"
          class:selected={globalIndex === list.selectedIndex}
          role="option"
          aria-selected={globalIndex === list.selectedIndex}
          title={item.toolTip || ''}
          onclick={() => onPick(globalIndex)}
          onmouseenter={() => { list.selectedIndex = globalIndex; list.updatePhantomText(); }}
        >
          <span class="completion-icon history-icon">↺</span>
          <span class="completion-text">{item.listItemText}</span>
          <span class="completion-type">history</span>
        </button>
      {/each}
      {#if grouped.nativeItems.length > 0}
        <div class="completion-separator"></div>
      {/if}
    {/if}
    {#each grouped.nativeItems as { item, globalIndex }}
      <button
        type="button"
        class="completion-item"
        class:selected={globalIndex === list.selectedIndex}
        role="option"
        aria-selected={globalIndex === list.selectedIndex}
        title={item.toolTip || ''}
        onclick={() => onPick(globalIndex)}
        onmouseenter={() => { list.selectedIndex = globalIndex; list.updatePhantomText(); }}
      >
        <span class="completion-icon">{getCompletionIcon(item.resultType)}</span>
        <span class="completion-text">{item.listItemText}</span>
        <span class="completion-type">{item.resultType}</span>
      </button>
    {/each}
  </div>
{/if}

<style>
  .completion-dropdown {
    position: absolute;
    bottom: 100%;
    left: 0;
    right: 0;
    overflow-y: auto;
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    box-shadow: 0 -4px 12px var(--scrim-overlay);
    z-index: 100;
    margin-bottom: 4px;
  }

  /* Flipped: the input row is near the top of the window, so the list hangs below it.
     The shadow flips with it — a shadow cast upward under a list that opens downward
     reads as the panel belonging to whatever is above it. */
  /* The previous list, held on screen until the reply for the new input arrives. Not interactive. */
  .completion-dropdown.ghost {
    pointer-events: none;
  }

  .completion-dropdown.placement-below {
    bottom: auto;
    top: 100%;
    margin-bottom: 0;
    margin-top: 4px;
    box-shadow: 0 4px 12px var(--scrim-overlay);
  }

  .completion-item {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    padding: var(--spacing-xs) var(--spacing-sm);
    width: 100%;
    text-align: left;
    background: transparent;
    border: none;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.9);
    cursor: pointer;
    transition: background-color 0.1s;
  }

  .completion-item:hover,
  .completion-item.selected {
    background-color: var(--bg-secondary);
  }

  .completion-icon {
    width: 1.5em;
    text-align: center;
    color: var(--accent-blue);
    flex-shrink: 0;
  }

  .completion-text {
    flex: 1;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .completion-type {
    color: var(--fg-muted);
    font-size: 0.8em;
    flex-shrink: 0;
  }

  /* Smart pipeline completion styles */
  .completion-group-header {
    display: flex;
    align-items: center;
    gap: var(--spacing-xs);
    padding: var(--spacing-xs) var(--spacing-sm);
    background-color: color-mix(in srgb, var(--accent-blue) 8%, var(--bg-primary));
    border-bottom: 1px solid var(--border-color);
    position: sticky;
    top: 0;
    z-index: 1;
  }

  .group-type-badge {
    font-size: 0.75em;
    font-weight: 600;
    color: var(--accent-blue);
    background: color-mix(in srgb, var(--accent-blue) 15%, var(--bg-secondary));
    padding: 1px 6px;
    border-radius: 3px;
    font-family: var(--font-mono);
  }

  .group-label {
    font-size: 0.75em;
    color: var(--fg-muted);
  }

  .smart-completion {
    border-left: 2px solid var(--accent-blue);
  }

  .smart-completion .completion-icon,
  .smart-icon {
    color: var(--accent-cyan);
  }

  .smart-completion .completion-type {
    color: var(--accent-blue);
    opacity: 0.8;
  }

  /* History completion styles */
  .history-completion {
    border-left: 2px solid var(--intent-warning);
  }

  .history-icon {
    color: var(--intent-warning);
  }

  .history-badge {
    color: var(--intent-warning);
    background: color-mix(in srgb, var(--intent-warning) 15%, var(--bg-secondary));
  }

  .frecency-badge {
    color: var(--accent-blue);
    background: color-mix(in srgb, var(--accent-blue) 15%, var(--bg-secondary));
  }

  .history-completion .completion-type {
    color: var(--intent-warning);
    opacity: 0.8;
  }

  .completion-separator {
    height: 1px;
    background-color: var(--border-color);
    margin: 2px 0;
  }
</style>
