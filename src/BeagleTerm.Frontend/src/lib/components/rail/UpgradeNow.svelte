<script lang="ts">
  /**
   * "Upgrade now" on a pending upgrade's badge (an upgrade waiting for agent chats to finish their turns). Inside a
   * clickable rail row, so it stops its own events, as the row's close control does. The daemon's waiting plan
   * proceeds; the chats it waited for are cut off and resume.
   */
  import { liveUpgradeStore } from '$lib/stores/live-upgrade.svelte';

  let { connectionKey }: { connectionKey: string | undefined } = $props();

  function go(e: Event) {
    e.stopPropagation();
    e.preventDefault();
    liveUpgradeStore.upgradeNow(connectionKey);
  }
</script>

<span
  class="upgrade-now"
  role="button"
  tabindex="0"
  title="Upgrade now: the chats it waits for are cut off, and resume on the new server"
  data-testid="upgrade-now"
  onmousedown={go}
  onclick={(e) => e.stopPropagation()}
  onkeydown={(e) => { if (e.key === 'Enter' || e.key === ' ') go(e); }}
>Upgrade now</span>

<style>
  .upgrade-now {
    cursor: pointer;
    color: var(--accent, var(--text-muted));
    text-decoration: underline;
    text-underline-offset: 2px;
    white-space: nowrap;
  }

  .upgrade-now:hover,
  .upgrade-now:focus-visible {
    color: var(--text-primary);
  }
</style>
