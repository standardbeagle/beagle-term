<script lang="ts">
  /**
   * The Undo for a swipe (`store.swipeClear`): the newest swiped row, with Undo, for the few seconds before it is
   * cleared on its host. Several swipes in a row stack: each Undo brings back its own, newest first.
   */
  import type { PendingClear } from '../mobile-inbox.svelte';

  interface Props {
    pending: readonly PendingClear[];
    onundo: (key: string) => void;
  }

  let { pending, onundo }: Props = $props();
  const newest = $derived(pending.length ? pending[pending.length - 1] : null);
</script>

{#if newest}
  <div class="snack" role="status" aria-live="polite" data-testid="mobile-undo-snackbar">
    <span class="text">{newest.text}{pending.length > 1 ? ` (+${pending.length - 1})` : ''}</span>
    <button type="button" class="undo" data-testid="mobile-undo" onclick={() => onundo(newest.key)}>Undo</button>
  </div>
{/if}

<style>
  .snack {
    position: fixed;
    left: calc(12px + env(safe-area-inset-left));
    right: calc(12px + env(safe-area-inset-right));
    /* Above the bottom bar (MobileApp .dock: 56px + padding). */
    bottom: calc(80px + env(safe-area-inset-bottom));
    z-index: 30;
    display: flex;
    align-items: center;
    gap: 12px;
    padding: 6px 6px 6px 16px;
    border-radius: 12px;
    background: var(--text-primary);
    color: var(--surface-base);
    box-shadow: 0 6px 20px rgb(0 0 0 / 30%);
  }

  .text {
    flex: 1;
    min-width: 0;
    font-size: 15px;
  }

  .undo {
    min-height: 44px;
    min-width: 72px;
    padding: 0 14px;
    border: none;
    border-radius: 8px;
    background: transparent;
    color: inherit;
    font: inherit;
    font-weight: 700;
    text-decoration: underline;
  }
</style>
