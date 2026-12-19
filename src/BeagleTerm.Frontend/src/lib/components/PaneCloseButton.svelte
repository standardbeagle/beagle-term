<script lang="ts">
  /**
   * The × on a desktop process's own header: the one Close (process-close.ts) — the same act and
   * the same name as the rail's menu, its ⋯ menu and a docked card's ×. Asks first when closing
   * ends running work.
   */
  import { closeActFor, type CloseAct } from '$lib/stores/process-close';
  import { cliOf } from '$lib/stores/console.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';

  interface Props {
    desktopId: string;
    processId: string;
    /** Runs before the close (a modal presentation leaves first). */
    beforeClose?: () => void;
    /**
     * The close of something that is not a desktop process of its own — a terminal block in a
     * shell's transcript (Terminal.svelte) — in place of the process's.
     */
    close?: CloseAct;
  }

  let { desktopId, processId, beforeClose, close }: Props = $props();

  // The desktop's CLI has no ×: closing it is closing the desktop (its ⋯ offers that). docs/features/cli.md
  const isCli = $derived(!close && cliOf(desktopStore.desktops.find((d) => d.id === desktopId))?.id === processId);
  const act = $derived(isCli ? null : close ?? closeActFor(desktopId, processId));
</script>

{#if act}
  <button
    type="button"
    class="pane-close"
    data-testid="pane-close"
    title={act.title}
    aria-label={act.label}
    onpointerdown={(e) => {
      // Not a press on the pane: that focuses it (a glance grows to live, and this × goes with the
      // glance before the click lands) or starts a header drag.
      e.stopPropagation();
    }}
    onclick={(e) => {
      e.stopPropagation();
      beforeClose?.();
      // Read at the press, not at render: what Close does follows the process's state.
      (close ?? closeActFor(desktopId, processId))?.run();
    }}
  >
    <svg viewBox="0 0 16 16" width="12" height="12" aria-hidden="true" focusable="false">
      <path d="M4 4l8 8M12 4l-8 8" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" />
    </svg>
  </button>
{/if}

<style>
  .pane-close {
    display: inline-flex;
    align-items: center;
    background: none;
    border: 1px solid transparent;
    border-radius: 3px;
    color: inherit;
    cursor: pointer;
    padding: 2px 4px;
    line-height: 1;
  }

  .pane-close:hover,
  .pane-close:focus-visible {
    border-color: var(--border-color);
    color: var(--intent-error);
  }
</style>
