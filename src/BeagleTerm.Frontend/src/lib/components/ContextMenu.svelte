<script lang="ts">
  export interface ContextMenuItem {
    label: string;
    action: () => void;
    disabled?: boolean;
  }

  interface Props {
    items: ContextMenuItem[];
    x: number;
    y: number;
    onClose: () => void;
  }

  import { placeMenu } from '$lib/utils/menu-placement';

  let { items, x, y, onClose }: Props = $props();

  let menuRef: HTMLDivElement | undefined = $state();
  /** Null until the menu is measured; drawn hidden at the click point for that one frame. */
  let placed = $state<{ left: number; top: number } | null>(null);

  // Measured once it is in the DOM: opened near the bottom or right edge (the taskbar), it flips to
  // open up or left so none of it is off screen (menu-placement.ts).
  $effect(() => {
    if (!menuRef) return;
    const rect = menuRef.getBoundingClientRect();
    placed = placeMenu({
      x, y, width: rect.width, height: rect.height,
      viewportWidth: window.innerWidth, viewportHeight: window.innerHeight
    });
  });

  function handleKeydown(e: KeyboardEvent) {
    if (e.key === 'Escape') {
      e.preventDefault();
      onClose();
    }
  }

  function handleClick(item: ContextMenuItem) {
    if (!item.disabled) {
      item.action();
      onClose();
    }
  }
</script>

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="context-menu-backdrop" onclick={onClose} onkeydown={handleKeydown}>
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div
    class="context-menu"
    bind:this={menuRef}
    style:left="{placed?.left ?? x}px"
    style:top="{placed?.top ?? y}px"
    style:visibility={placed ? 'visible' : 'hidden'}
    onclick={(e) => e.stopPropagation()}
    onkeydown={handleKeydown}
  >
    {#each items as item}
      <button
        class="context-menu-item"
        class:disabled={item.disabled}
        onclick={() => handleClick(item)}
        disabled={item.disabled}
      >
        {item.label}
      </button>
    {/each}
  </div>
</div>

<style>
  .context-menu-backdrop {
    position: fixed;
    inset: 0;
    z-index: 9999;
  }

  .context-menu {
    position: fixed;
    min-width: 140px;
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    box-shadow: 0 4px 12px var(--scrim-overlay);
    padding: 4px 0;
    z-index: 10000;
  }

  .context-menu-item {
    display: block;
    width: 100%;
    padding: 6px 14px;
    background: transparent;
    border: none;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.85);
    text-align: left;
    cursor: pointer;
    white-space: nowrap;
  }

  .context-menu-item:hover:not(:disabled) {
    background: var(--bg-hover, var(--bg-tertiary));
  }

  .context-menu-item.disabled {
    opacity: 0.4;
    cursor: default;
  }
</style>
