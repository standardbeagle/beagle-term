<script lang="ts">
  /**
   * Where the interview popup is mounted: once, by the app shell, at the overlay layer — never inside
   * a pane or a dock card (a dock card's miniature is pointer-events:none and the card scales on
   * press). Shows `interviewPopup.target`'s surface, and closes when that surface is gone.
   *
   * Only for a host from before posts: everywhere else an interview is a thread of posts and opens in the
   * post column, never over the terminals — a request for this popup is redirected there.
   */
  import { surfaces } from '$lib/stores/surfaces.svelte';
  import { interviewPopup } from '$lib/stores/interview-popup.svelte';
  import InterviewPopupDialog from './InterviewPopupDialog.svelte';
  import { openSurfacePost, surfaceRoute } from '$lib/utils/post-open';

  const target = $derived(interviewPopup.target);
  const surface = $derived(target
    ? surfaces.all.find((s) => s.ownerProcessId === target.ownerProcessId && s.id === target.id) ?? null
    : null);

  // The surface went (the agent closed it, it was dismissed, its host went away): nothing to show.
  $effect(() => {
    if (target && !surface) interviewPopup.close();
  });

  /** An interview on a host that keeps posts never opens here: its thread is in the post column. */
  const redirected = $derived(!!surface && surfaceRoute(surface) === 'post');
  $effect(() => {
    if (!surface || !redirected) return;
    const { ownerProcessId, id } = surface;
    interviewPopup.close();
    openSurfacePost(ownerProcessId, id);
  });
</script>

{#if surface && !redirected}
  {#key `${surface.ownerProcessId}\u001f${surface.id}`}
    <InterviewPopupDialog {surface} onClose={() => interviewPopup.close()} />
  {/key}
{/if}
