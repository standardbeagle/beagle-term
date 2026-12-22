<script lang="ts">
  /**
   * The first-run tour: a few cards in a corner, never over the work (no backdrop, nothing blocked). It opens by
   * itself once, when the "First-run tour" setting is on, and never under automation; Go to → "tour" opens it again.
   */
  import { onMount } from 'svelte';
  import { preferences } from '$lib/stores/preferences.svelte';
  import { assistEnabled, assistTour, assistTourSeen } from '$lib/stores/assist-preferences.svelte';
  import { assistTourControl } from './assist-tour.svelte';
  import { shouldAutoStartTour, TOUR_STEPS } from './assist-model';

  let step = $state(0);

  onMount(() => {
    // Preferences answer asynchronously: decide once the "seen" record has loaded, not on its default.
    const timer = setInterval(() => {
      if (!preferences.isLoaded(assistTourSeen.id)) return;
      clearInterval(timer);
      const automated = typeof navigator !== 'undefined' && navigator.webdriver === true;
      if (shouldAutoStartTour({ enabled: assistEnabled.value && assistTour.value, seen: assistTourSeen.value, loaded: true, automated }))
        assistTourControl.start();
    }, 500);
    return () => clearInterval(timer);
  });

  function finish() {
    assistTourSeen.set(true);
    assistTourControl.stop();
    step = 0;
  }
</script>

{#if assistTourControl.open}
  {@const s = TOUR_STEPS[step]}
  <div class="tour" role="dialog" aria-label="PowerShell tour" data-testid="assist-tour">
    <div class="count">{step + 1} / {TOUR_STEPS.length}</div>
    <div class="title">{s.title}</div>
    <p class="body">{s.body}</p>
    <div class="actions">
      <button type="button" class="skip" onclick={finish}>{step === TOUR_STEPS.length - 1 ? 'Close' : 'Skip'}</button>
      {#if step > 0}<button type="button" onclick={() => (step -= 1)}>Back</button>{/if}
      {#if step < TOUR_STEPS.length - 1}
        <button type="button" class="primary" onclick={() => (step += 1)}>Next</button>
      {:else}
        <button type="button" class="primary" onclick={finish}>Done</button>
      {/if}
    </div>
  </div>
{/if}

<style>
  .tour { position: fixed; right: 16px; bottom: 72px; z-index: 800; width: 320px; padding: 12px 14px; font-size: calc(13 * var(--px));
    background: var(--surface-overlay, #1e1e1e); color: var(--text-primary, #ddd); border: 1px solid var(--accent, #2a6ad0); border-radius: 8px;
    box-shadow: 0 6px 24px rgba(0,0,0,.45); }
  .count { font-size: calc(11 * var(--px)); opacity: 0.6; }
  .title { font-weight: 600; margin: 2px 0 4px; }
  .body { margin: 0 0 10px; opacity: 0.9; line-height: 1.4; }
  .actions { display: flex; gap: 6px; justify-content: flex-end; }
  .actions button { background: none; border: 1px solid var(--border-color, #555); color: inherit; border-radius: 3px; padding: 2px 10px; cursor: pointer; }
  .actions .skip { margin-right: auto; border-color: transparent; opacity: 0.7; }
  .actions .primary { background: var(--accent, #2a6ad0); border-color: transparent; color: var(--text-on-accent); }
</style>
