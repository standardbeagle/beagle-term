<script lang="ts">
  /**
   * The surfaces a terminal's program posted, above its output beside the live shelf: pinned notes
   * first (collapsed to a line, so they never crowd the transcript), then panels. Inline and overlay
   * placements are drawn elsewhere and are not shown here.
   */
  import { surfaces } from '$lib/stores/surfaces.svelte';
  import SurfaceCard from './SurfaceCard.svelte';

  interface Props {
    processId: string | null | undefined;
    /** The daemon's id for this process, which is what surfaces are owned by when it differs. */
    daemonProcessId?: string | null;
  }

  let { processId, daemonProcessId = null }: Props = $props();

  const pinned = $derived(surfaces.forProcess(processId, 'pinned', daemonProcessId));
  const panels = $derived(surfaces.forProcess(processId, 'panel', daemonProcessId));
</script>

{#if pinned.length || panels.length}
  <div class="surface-strip" data-testid="surface-strip">
    {#each pinned as s (s.sessionManagerId + s.id)}
      <SurfaceCard surface={s} compact />
    {/each}
    {#each panels as s (s.sessionManagerId + s.id)}
      <SurfaceCard surface={s} />
    {/each}
  </div>
{/if}

<style>
  .surface-strip {
    flex: 0 0 auto;
    display: flex;
    flex-direction: column;
    gap: 4px;
    padding: 4px var(--spacing-sm);
    background-color: var(--bg-secondary);
    border-bottom: 1px solid var(--border-color);
    max-height: 50vh;
    overflow: auto;
    min-width: 0;
  }
</style>
