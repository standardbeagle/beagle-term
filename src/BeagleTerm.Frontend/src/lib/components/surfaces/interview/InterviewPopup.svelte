<script lang="ts">
  /**
   * Where the interview popup is mounted: once, by the app shell, at the overlay layer — never inside
   * a pane or a dock card (a dock card's miniature is pointer-events:none and the card scales on
   * press). Shows `interviewPopup.target`'s surface, and closes when that surface is gone.
   */
  import { surfaces } from '$lib/stores/surfaces.svelte';
  import { interviewPopup } from '$lib/stores/interview-popup.svelte';
  import InterviewPopupDialog from './InterviewPopupDialog.svelte';

  const target = $derived(interviewPopup.target);
  const surface = $derived(target
    ? surfaces.all.find((s) => s.ownerProcessId === target.ownerProcessId && s.id === target.id) ?? null
    : null);

  // The surface went (the agent closed it, it was dismissed, its host went away): nothing to show.
  $effect(() => {
    if (target && !surface) interviewPopup.close();
  });
</script>

{#if surface}
  {#key `${surface.ownerProcessId}\u001f${surface.id}`}
    <InterviewPopupDialog {surface} onClose={() => interviewPopup.close()} />
  {/key}
{/if}
