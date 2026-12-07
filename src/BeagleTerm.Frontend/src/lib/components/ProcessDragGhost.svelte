<script lang="ts">
  /**
   * The chip that follows the pointer while a full-size process is carried toward the dock
   * (process-drag.svelte.ts): its name, and what a release does where it is. It follows the pointer
   * and nothing else moves — no animation (#83). A rail row lifts itself instead and draws none.
   */
  import { processDrag } from '$lib/stores/process-drag-live';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { processTitle } from '$lib/stores/process-title';

  const drag = $derived(processDrag.current?.ghost ? processDrag.current : null);
  const name = $derived.by(() => {
    if (!drag) return '';
    const proc = desktopStore.desktops.find((d) => d.id === drag.desktopId)?.processes.find((p) => p.id === drag.processId);
    return proc ? processTitle(proc) : '';
  });
</script>

{#if drag}
  <div class="process-drag-ghost" class:over={drag.overDock} data-testid="process-drag-ghost" aria-hidden="true"
    style:left="{drag.x + 12}px" style:top="{drag.y + 12}px">
    <span class="name">{name}</span>
    <span class="hint">{drag.overDock ? 'Release to dock' : 'Drag to the dock · Esc cancels'}</span>
  </div>
{/if}

<style>
  .process-drag-ghost {
    position: fixed;
    z-index: 10000;
    pointer-events: none;
    display: flex;
    flex-direction: column;
    gap: 1px;
    max-width: 240px;
    padding: 4px 8px;
    border-radius: 4px;
    border: 1px solid var(--border-color);
    background: var(--bg-secondary);
    color: var(--text-primary);
    box-shadow: 0 4px 14px rgba(0, 0, 0, 0.3);
    font-size: 11px;
  }

  .process-drag-ghost.over {
    border-color: var(--accent, #4a9eff);
  }

  .name {
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .hint {
    opacity: 0.7;
    font-size: 10px;
  }
</style>
