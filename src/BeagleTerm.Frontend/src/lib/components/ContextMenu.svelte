<script lang="ts">
  export interface ContextMenuItem {
    label: string;
    action: () => void;
    disabled?: boolean;
    /** Shown on hover (the whole text when the label is shortened). */
    title?: string;
    /** The action opens the next menu itself, so choosing it must not close the menu stack. */
    keepOpen?: boolean;
    /** The item's `data-testid`, for a menu whose items tests address. */
    testId?: string;
    /** A rule above the item: the start of another group (the actions scripts added, after the window's own). */
    separatorBefore?: boolean;
  }

  interface Props {
    items: ContextMenuItem[];
    x: number;
    y: number;
    onClose: () => void;
    /** The menu's accessible name. */
    label?: string;
  }

  import { tick } from 'svelte';
  import { placeMenu } from '$lib/utils/menu-placement';

  let { items, x, y, onClose, label }: Props = $props();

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

  // Keyboard first: the first item takes focus as the menu opens, so a menu opened with the Menu key
  // (or any gesture) is usable without a pointer. Arrow keys, Home and End move between items.
  // After tick: the menu is drawn hidden until it is placed, and this effect can run before the flush
  // that makes it visible. A browser refuses focus to a hidden element, so the focus stayed on the
  // button that opened the menu and Escape never reached it (happy-dom does not check, so only E2E saw it).
  $effect(() => {
    if (!menuRef || !placed) return;
    const menu = menuRef;
    void tick().then(() => {
      if (menu.isConnected && !menu.contains(document.activeElement)) enabledButtons()[0]?.focus({ preventScroll: true });
    });
  });

  function enabledButtons(): HTMLButtonElement[] {
    return menuRef ? Array.from(menuRef.querySelectorAll<HTMLButtonElement>('button.context-menu-item:not(:disabled)')) : [];
  }

  function moveFocus(step: number | 'first' | 'last') {
    const buttons = enabledButtons();
    if (buttons.length === 0) return;
    const at = buttons.indexOf(document.activeElement as HTMLButtonElement);
    const next = step === 'first' ? 0 : step === 'last' ? buttons.length - 1
      : (at < 0 ? (step > 0 ? 0 : buttons.length - 1) : (at + step + buttons.length) % buttons.length);
    buttons[next].focus();
  }

  function handleKeydown(e: KeyboardEvent) {
    switch (e.key) {
      case 'Escape':
      case 'Tab':
        e.preventDefault();
        onClose();
        return;
      case 'ArrowDown':
        e.preventDefault();
        moveFocus(1);
        return;
      case 'ArrowUp':
        e.preventDefault();
        moveFocus(-1);
        return;
      case 'Home':
        e.preventDefault();
        moveFocus('first');
        return;
      case 'End':
        e.preventDefault();
        moveFocus('last');
        return;
    }
  }

  function handleClick(item: ContextMenuItem) {
    if (!item.disabled) {
      item.action();
      if (!item.keepOpen) onClose();
    }
  }
</script>

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="context-menu-backdrop" onclick={onClose} onkeydown={handleKeydown}>
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div
    class="context-menu"
    role="menu"
    tabindex="-1"
    aria-label={label}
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
        role="menuitem"
        data-testid={item.testId}
        title={item.title}
        class:disabled={item.disabled}
        class:separated={item.separatorBefore}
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
    /* A menu taller than the window scrolls inside itself, and one wider wraps: with neither, the rows past the edge
       could not be reached (a desktop's menu on a laptop at 200 % is taller than its 540 px). max-content, or a menu
       opened near the right edge is measured squeezed against it. */
    box-sizing: border-box;
    width: max-content;
    min-width: 140px;
    max-width: min(480px, calc(100vw - 8px));
    max-height: calc(100vh - 8px);
    overflow-y: auto;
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
    overflow-wrap: anywhere;
  }

  .context-menu-item:hover:not(:disabled),
  .context-menu-item:focus-visible {
    background: var(--bg-hover, var(--bg-tertiary));
  }

  .context-menu-item.separated {
    margin-top: 4px;
    border-top: 1px solid var(--border-color);
    padding-top: 8px;
  }

  .context-menu-item.disabled {
    opacity: 0.4;
    cursor: default;
  }
</style>
