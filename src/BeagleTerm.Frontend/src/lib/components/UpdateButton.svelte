<script lang="ts">
  import { updateStore } from '$lib/stores/update.svelte';

  // Applying ends the local session daemon (and every local session), so it takes two clicks.
  let confirming = $state(false);
  // A manual upgrade (Linux, macOS): the button copies the installer command instead of downloading.
  let copied = $state(false);
  const s = $derived(updateStore.state);

  async function onclick() {
    if (s.manualUpgradeCommand) {
      try {
        await navigator.clipboard.writeText(s.manualUpgradeCommand);
        copied = true;
      } catch {
        copied = false;
      }
      return;
    }
    if (s.phase === 'available') updateStore.download();
    else if (s.phase === 'ready') {
      if (!confirming) { confirming = true; return; }
      updateStore.apply();
    }
  }

  const label = $derived(
    s.manualUpgradeCommand
      ? (copied ? 'Copied: paste it in a terminal' : `BeagleTerm ${s.availableVersion} is available: copy upgrade command`)
      : s.phase === 'available' ? `Update to ${s.availableVersion}`
      : s.phase === 'downloading' ? `Downloading ${s.progress ?? 0}%`
      : confirming ? 'Restart now? Local sessions will end'
      : 'Restart to update'
  );
  const title = $derived(
    s.manualUpgradeCommand
      ? `Run in a terminal to upgrade (re-running the installer upgrades in place):\n${s.manualUpgradeCommand}`
      : (s.notes ?? `Current version ${s.currentVersion}`)
  );
</script>

{#if updateStore.visible}
  <button
    type="button"
    class="status-btn update-btn"
    data-testid="update-button"
    disabled={s.phase === 'downloading'}
    {title}
    {onclick}
    onblur={() => { confirming = false; copied = false; }}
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
