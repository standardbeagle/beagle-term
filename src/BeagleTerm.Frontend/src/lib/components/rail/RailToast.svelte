<script lang="ts">
  /** The line above the rail's footer: the close toast with its Undo, or a key notice. */
  import { railStore } from '$lib/stores/rail.svelte';
  import RailIcon from './rail-icons.svelte';
</script>

{#if railStore.toast}
  {@const t = railStore.toast}
  <div class="rail-toast" data-testid="rail-toast" data-kind={t.kind}>
    <span class="rail-toast-text">{t.text}</span>
    {#if t.undo}
      <button type="button" class="rail-toast-btn" onclick={() => t.undo?.()}>Undo</button>
    {/if}
    <button type="button" class="rail-toast-x" aria-label="Dismiss" onclick={() => railStore.dismissToast()}>
      <RailIcon name="x" size={10} />
    </button>
  </div>
{/if}

<style>
  .rail-toast {
    display: flex;
    align-items: center;
    gap: 6px;
    margin: 4px 8px;
    padding: 6px 6px 6px 10px;
    border-radius: 6px;
    background: var(--surface-overlay);
    border: 1px solid var(--border-strong);
    box-shadow: 0 2px 8px rgb(0 0 0 / 0.18);
    font-size: var(--fs-meta);
    line-height: 1.35;
  }

  .rail-toast-text {
    flex: 1;
    min-width: 0;
    overflow-wrap: anywhere;
  }

  .rail-toast-btn {
    flex: none;
    height: 22px;
    padding: 0 8px;
    border: 1px solid var(--border-strong);
    border-radius: 4px;
    background: transparent;
    color: var(--accent);
    font: inherit;
    font-weight: 600;
    cursor: pointer;
  }

  .rail-toast-btn:hover {
    background: var(--surface-hover);
  }

  .rail-toast-x {
    flex: none;
    display: grid;
    place-items: center;
    width: 20px;
    height: 20px;
    border: none;
    border-radius: 4px;
    background: transparent;
    color: var(--text-muted);
    cursor: pointer;
  }

  .rail-toast-x:hover {
    color: var(--text-primary);
    background: var(--surface-hover);
  }

  .rail-toast-btn:focus-visible,
  .rail-toast-x:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }
</style>
