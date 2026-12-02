<script lang="ts">
  /**
   * The surfaces a terminal's program posted, above its output beside the live shelf: pinned notes
   * first (collapsed to a line, so they never crowd the transcript), then panels. Inline and overlay
   * placements are drawn elsewhere and are not shown here.
   *
   * An interview is never drawn here, whatever its placement: it gets a button attached to the pane
   * (`InterviewChip`) that opens the interview popup. Drawn inline it took a fixed-height block of
   * the pane with its own scrollbar, and a second question's inputs ended up under the terminal.
   */
  import { surfaces } from '$lib/stores/surfaces.svelte';
  import { isInterview } from '$lib/stores/interview-popup.svelte';
  import SurfaceCard from './SurfaceCard.svelte';
  import InterviewChip from './interview/InterviewChip.svelte';

  interface Props {
    processId: string | null | undefined;
    /** The daemon process ids behind this one, which are what surfaces are owned by (`forProcess`). */
    owners?: readonly (string | null | undefined)[];
  }

  let { processId, owners = [] }: Props = $props();

  // An interview's button stays while its answer is with the agent ("Sent — waiting for the agent");
  // anything else that was answered has left for its project's archive.
  const mine = $derived(surfaces.forProcess(processId, undefined, owners, { includeAnswered: true }));
  const interviews = $derived(mine.filter(isInterview));
  const rest = $derived(mine.filter((s) => !isInterview(s) && s.review?.state !== 'submitted'));
  const pinned = $derived(rest.filter((s) => s.placement === 'pinned'));
  const panels = $derived(rest.filter((s) => s.placement === 'panel'));
</script>

{#if interviews.length || pinned.length || panels.length}
  <div class="surface-strip" data-testid="surface-strip">
    {#if interviews.length}
      <div class="chips">
        {#each interviews as s (s.sessionManagerId + s.id)}
          <InterviewChip surface={s} />
        {/each}
      </div>
    {/if}
    {#each pinned as s (s.sessionManagerId + s.id)}
      <SurfaceCard surface={s} compact />
    {/each}
    {#each panels as s (s.sessionManagerId + s.id)}
      <SurfaceCard surface={s} />
    {/each}
  </div>
{/if}

<style>
  .chips {
    display: flex;
    flex-wrap: wrap;
    gap: 4px;
    min-width: 0;
  }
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
