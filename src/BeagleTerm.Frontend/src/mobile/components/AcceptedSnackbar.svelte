<script lang="ts">
  /** What came of a press on a notice's button (`store.accepted`), for the few seconds it is said: its row has left the list. */
  interface Props {
    text: string | null;
    /** An Undo is showing in its place: this one goes above it. */
    raised?: boolean;
  }

  let { text, raised = false }: Props = $props();
</script>

<div role="status" aria-live="polite">
  {#if text}
    <p class="snack" class:raised data-testid="mobile-accepted"><span aria-hidden="true">&#x2713;</span> {text}</p>
  {/if}
</div>

<style>
  .snack {
    position: fixed;
    left: calc(12px + env(safe-area-inset-left));
    right: calc(12px + env(safe-area-inset-right));
    /* Above the bottom bar (MobileApp .dock: 56px + padding). */
    bottom: calc(80px + env(safe-area-inset-bottom));
    z-index: 30;
    margin: 0;
    padding: 14px 16px;
    border-radius: 12px;
    background: var(--text-primary);
    color: var(--surface-base);
    box-shadow: 0 6px 20px rgb(0 0 0 / 30%);
    font-size: 15px;
  }

  .raised {
    bottom: calc(148px + env(safe-area-inset-bottom));
  }
</style>
