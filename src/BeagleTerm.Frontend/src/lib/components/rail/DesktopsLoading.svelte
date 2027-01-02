<script lang="ts">
  /** The desktop list while it is empty: still loading, or lost, with a way to ask again. */
  import { restoreStatus } from '$lib/stores/restore-status.svelte';
  import RailIcon from './rail-icons.svelte';

  let { collapsed }: { collapsed: boolean } = $props();
</script>

<div
  class="sidebar-empty"
  class:failed={restoreStatus.isBootstrapFailed}
  data-testid="sidebar-desktops-empty"
  role="status"
>
  {#if restoreStatus.isBootstrapFailed}
    <span class="empty-title">Could not load your desktops.</span>
    {#if !collapsed && restoreStatus.error}<span class="empty-detail">{restoreStatus.error}</span>{/if}
    <button type="button" class="sidebar-retry" onclick={() => restoreStatus.retry()}>
      <RailIcon name="retry" />
      {#if !collapsed}<span>Retry</span>{/if}
    </button>
  {:else}
    <span class="empty-loading" aria-hidden="true"></span>
    {#if !collapsed}<span>Loading desktops…</span>{/if}
  {/if}
</div>

<style>
  .sidebar-empty {
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 6px;
    margin: 4px 6px;
    padding: 12px 8px;
    color: var(--text-muted);
    font-size: var(--fs-meta);
    text-align: center;
  }

  .sidebar-empty.failed .empty-title {
    color: var(--tx-error);
    font-weight: 600;
  }

  .empty-detail {
    color: var(--text-subtle);
    overflow-wrap: anywhere;
  }

  .empty-loading {
    width: 12px;
    height: 12px;
    border-radius: 50%;
    border: 1.5px solid color-mix(in srgb, var(--st-working) 28%, transparent);
    border-top-color: var(--st-working);
    animation: rail-spin 1.1s linear infinite;
  }

  @keyframes rail-spin {
    to { transform: rotate(360deg); }
  }

  @media (prefers-reduced-motion: reduce) {
    .empty-loading { animation: none; }
  }

  :global(:root[data-dormant]) .empty-loading {
    animation: none;
  }

  .sidebar-retry {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    height: 24px;
    padding: 0 10px;
    background: var(--surface-base);
    color: var(--text-primary);
    border: 1px solid var(--border-strong);
    border-radius: 4px;
    cursor: pointer;
    font: inherit;
  }

  .sidebar-retry:hover {
    background: var(--surface-hover);
  }

  .sidebar-retry:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }
</style>
