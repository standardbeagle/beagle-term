<script lang="ts">
  import { updateStore } from '$lib/stores/update.svelte';

  // Applying ends the local session daemon (and every local session), so it takes two clicks.
  let confirming = $state(false);
  const s = $derived(updateStore.state);

  function onclick() {
    if (s.phase === 'available') updateStore.download();
    else if (s.phase === 'ready') {
      if (!confirming) { confirming = true; return; }
      updateStore.apply();
    }
  }

  const label = $derived(
    s.phase === 'available' ? `Update to ${s.availableVersion}`
      : s.phase === 'downloading' ? `Downloading ${s.progress ?? 0}%`
      : confirming ? 'Restart now? Local sessions will end'
      : 'Restart to update'
  );
</script>

{#if updateStore.visible}
  <button
    type="button"
    class="status-btn update-btn"
    data-testid="update-button"
    disabled={s.phase === 'downloading'}
    title={s.notes ?? `Current version ${s.currentVersion}`}
    {onclick}
    onblur={() => (confirming = false)}
  >
    {label}
  </button>
  {#if s.error}<span class="update-error" role="alert">{s.error}</span>{/if}
  <span class="status-separator">|</span>
{/if}

<style>
  .update-btn { font-weight: 600; }
  .update-error { color: var(--ansi-red); font-size: 0.85em; }
</style>
