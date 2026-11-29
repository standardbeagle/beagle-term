<script lang="ts">
  /**
   * "Ended": what terminals that have exited left pinned. The daemon keeps a gone owner's pinned
   * surfaces read-only (bounded: SurfaceStore.MaxEnded, for a day) and nothing else can show them —
   * their strip went with their terminal — so the rail lists them here for the user to dismiss,
   * one at a time or all at once. The daemon decides who may close what; this only asks it.
   */
  import { surfaces, type Surface } from '$lib/stores/surfaces.svelte';

  interface Props {
    collapsed: boolean;
  }

  let { collapsed }: Props = $props();

  const ended = $derived(surfaces.ended);
  let expanded = $state(false);
  let error = $state<string | null>(null);
  let busy = $state(false);

  function label(s: Surface): string {
    return s.title || s.id;
  }

  function from(s: Surface): string {
    return s.emitter?.paneId || s.emitter?.name || s.ownerProcessId;
  }

  async function dismiss(s: Surface) {
    error = await surfaces.dismiss(s);
  }

  async function clearAll() {
    busy = true;
    try {
      error = await surfaces.dismissAll(ended);
    } finally {
      busy = false;
    }
  }
</script>

{#if ended.length > 0 && !collapsed}
  <div class="ended-section" data-testid="ended-surfaces">
    <div class="ended-header-row">
      <button
        type="button"
        class="ended-header"
        aria-expanded={expanded}
        onclick={() => (expanded = !expanded)}
      >
        <span class="ended-caret">{expanded ? '▾' : '▸'}</span>
        <span>Ended</span>
        <span class="ended-count">{ended.length}</span>
      </button>
      {#if expanded}
        <button type="button" class="ended-clear" data-act="clear-ended" disabled={busy} onclick={clearAll}>Clear all</button>
      {/if}
    </div>
    {#if expanded}
      <ul class="ended-list">
        {#each ended as s (`${s.sessionManagerId}|${s.ownerProcessId}|${s.id}`)}
          <li class="ended-item" data-surface-id={s.id}>
            <span class="ended-name" title={label(s)}>
              <span class="ended-title">{label(s)}</span>
              <span class="ended-meta">from {from(s)} · exited</span>
            </span>
            <button
              type="button"
              class="ended-action"
              aria-label={`Dismiss ${label(s)}`}
              title={`Dismiss ${label(s)}`}
              onclick={() => dismiss(s)}
            >×</button>
          </li>
        {/each}
      </ul>
      {#if error}<div class="ended-error" role="status">{error}</div>{/if}
    {/if}
  </div>
{/if}

<style>
  .ended-section {
    margin-top: 10px;
    border-top: 1px solid var(--border-color, #333);
    padding-top: 6px;
  }

  .ended-header-row {
    display: flex;
    align-items: center;
  }

  .ended-header {
    display: flex;
    align-items: center;
    gap: 6px;
    flex: 1;
    background: none;
    border: none;
    padding: 4px 8px;
    cursor: pointer;
    color: var(--text-muted, #999);
    font-size: 0.72rem;
    text-transform: uppercase;
    letter-spacing: 0.04em;
  }

  .ended-header:hover {
    color: var(--text-primary, #eee);
  }

  .ended-caret {
    font-size: 0.6rem;
  }

  .ended-count {
    margin-left: auto;
    opacity: 0.8;
  }

  .ended-clear {
    background: none;
    border: none;
    color: var(--text-muted, #999);
    cursor: pointer;
    font-size: 0.68rem;
    padding: 2px 6px;
    border-radius: 4px;
  }

  .ended-clear:hover:not(:disabled) {
    background: var(--surface-selected, #383838);
    color: var(--text-primary, #eee);
  }

  .ended-list {
    list-style: none;
    margin: 0;
    padding: 0;
  }

  .ended-item {
    display: flex;
    align-items: center;
    gap: 2px;
    padding: 2px 4px 2px 8px;
    border-radius: 4px;
  }

  .ended-item:hover {
    background: var(--bg-hover, #2a2a2a);
  }

  .ended-name {
    display: flex;
    flex-direction: column;
    gap: 1px;
    flex: 1;
    min-width: 0;
    padding: 3px 2px;
  }

  .ended-title {
    font-size: 0.82rem;
    color: var(--text-primary);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .ended-meta {
    font-size: 0.68rem;
    color: var(--text-muted, #888);
  }

  .ended-action {
    background: none;
    border: none;
    color: var(--text-muted, #999);
    cursor: pointer;
    padding: 2px 5px;
    border-radius: 4px;
    font-size: 0.9rem;
    line-height: 1;
    flex-shrink: 0;
  }

  .ended-action:hover {
    background: var(--surface-selected, #383838);
    color: var(--tx-error, #e06c6c);
  }

  .ended-error {
    padding: 2px 8px;
    font-size: 0.68rem;
    color: var(--tx-error);
  }
</style>
