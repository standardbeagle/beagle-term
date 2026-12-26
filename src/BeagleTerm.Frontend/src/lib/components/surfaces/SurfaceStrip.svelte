<script lang="ts">
  /**
   * The surfaces a terminal's program posted, above its output beside the live shelf: pinned notes
   * (collapsed to a line, so they never crowd the transcript). A terminal's panels are its pane's tabs
   * (PaneTabs); only a strip with no pane around it draws them here (`panels`). Inline placements are drawn
   * elsewhere and are not shown here.
   *
   * A pinned page (a frame) is a button here that opens it in the window's panel: a page is read there, never in a strip above a terminal.
   *
   * An interview is never drawn here, whatever its placement: it gets a button attached to the pane
   * (`InterviewChip`) that opens it in the window's panel. Drawn inline it took a fixed-height block of
   * the pane with its own scrollbar, and a second question's inputs ended up under the terminal.
   *
   * A surface that ASKS (an interview, one its emitter waits on) is a post, and a post never renders among
   * the terminals: on a host that keeps posts it shows only as the button in this terminal's title bar (PostMarker,
   * Terminal.svelte), which opens it in the window's panel, whatever placement it asked for; with no title bar around
   * the strip (`panels`) the marker is here. Where each goes is post-placement.ts's
   * decision. On a host from before posts the same marker opens the panel at the surface itself.
   */
  import { surfaces } from '$lib/stores/surfaces.svelte';
  import { interviewIsLive } from '$lib/stores/interview-popup.svelte';
  import SurfaceCard from './SurfaceCard.svelte';
  import PageChip from './PageChip.svelte';
  import InterviewChip from './interview/InterviewChip.svelte';
  import PostMarker from '../posts/PostMarker.svelte';
  import { surfaceRoute } from '$lib/utils/post-open';

  interface Props {
    processId: string | null | undefined;
    /** The daemon process ids behind this one, which are what surfaces are owned by (`forProcess`). */
    owners?: readonly (string | null | undefined)[];
    /**
     * Whether panels are drawn here. A terminal's pane gives them its tabs instead (PaneTabs, model
     * `pane-tabs`): a panel takes the pane, it is never squeezed above the output. A strip with no pane
     * around it (the fleet panel's) still draws them.
     */
    panels?: boolean;
  }

  let { processId, owners = [], panels: drawPanels = true }: Props = $props();

  // An interview's button stays while its answer is with the agent ("Sent — waiting for the agent");
  // anything else that was answered has left for its project's archive.
  const all = $derived(surfaces.forProcess(processId, undefined, owners, { includeAnswered: true }));
  const interviews = $derived(all.filter((s) => interviewIsLive(s) && surfaceRoute(s) === 'legacy'));
  const rest = $derived(all.filter((s) => surfaceRoute(s) === 'display'));
  const pinned = $derived(rest.filter((s) => s.placement === 'pinned' && s.kind !== 'frame'));
  const pages = $derived(rest.filter((s) => s.placement === 'pinned' && s.kind === 'frame'));
  const panels = $derived(drawPanels ? rest.filter((s) => s.placement === 'panel') : []);
</script>

{#if drawPanels}<div class="post-marker-row"><PostMarker owners={[processId, ...owners]} /></div>{/if}
{#if interviews.length || pages.length || pinned.length || panels.length}
  <div class="surface-strip" data-testid="surface-strip">
    {#if interviews.length || pages.length}
      <div class="chips">
        {#each interviews as s (s.sessionManagerId + s.id)}
          <InterviewChip surface={s} />
        {/each}
        {#each pages as s (s.sessionManagerId + s.id)}
          <PageChip surface={s} />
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
  .post-marker-row:empty {
    display: none;
  }
  .post-marker-row {
    flex: 0 0 auto;
    padding: 2px var(--spacing-sm);
    background-color: var(--bg-secondary);
    border-bottom: 1px solid var(--border-color);
  }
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
    /* A wheel that reaches the end of the strip stays here; it never scrolls the transcript under it. */
    overscroll-behavior: contain;
    min-width: 0;
  }
</style>
