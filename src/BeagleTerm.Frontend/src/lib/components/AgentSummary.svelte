<script lang="ts">
  /**
   * The standing answer to "does anything need me?", across every desktop and host: counts of the
   * terminals that need input and that are working, with the needing-input ones' own words in the
   * tooltip. Clicking opens the go-to overlay already filtered to that state. Shows nothing while
   * every terminal is idle, so it only takes space when there is something to look at.
   */
  import type { Desktop } from '$lib/types/desktop';
  import { interruptions } from '$lib/stores/interruptions.svelte';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { getConnectionKind, getHostname } from '$lib/utils/source';
  import { buildGotoEntries, countByState, type GotoState } from '$lib/utils/goto-entries';

  interface Props {
    desktops: Desktop[];
    activeDesktopId: string | null;
    onOpen: (states: GotoState[]) => void;
  }

  let { desktops, activeDesktopId, onOpen }: Props = $props();

  const entries = $derived(
    buildGotoEntries(desktops, activeDesktopId, {
      activity: (key) => processActivity.get(key),
      interruption: (id) => interruptions.forOwner(id),
      host: (p) =>
        getConnectionKind(p.sessionManagerId) !== 'local' ? getHostname(p.sessionManagerId) || undefined : undefined
    })
  );
  const counts = $derived(countByState(entries));
  const waitingTitle = $derived(
    entries
      .filter((e) => e.state === 'needs-input')
      .map((e) => `${e.name} (${e.desktopName}${e.host ? ` · ${e.host}` : ''})${e.detail ? `: ${e.detail}` : ''}`)
      .join('\n')
  );
</script>

{#if counts['needs-input'] > 0}
  <button
    type="button"
    class="status-btn agents-btn waiting"
    title={waitingTitle}
    onclick={() => onOpen(['needs-input'])}
  >
    {counts['needs-input']} need{counts['needs-input'] === 1 ? 's' : ''} you
  </button>
  <span class="status-separator">|</span>
{/if}
{#if counts.working > 0}
  <button
    type="button"
    class="status-btn agents-btn working"
    title="Terminals that are working"
    onclick={() => onOpen(['working'])}
  >
    {counts.working} working
  </button>
  <span class="status-separator">|</span>
{/if}

<style>
  /* Same look as the status bar's other buttons (those rules are scoped to App.svelte). */
  .status-separator { color: var(--border-color); margin: 0 var(--spacing-xs); }
  .status-btn {
    padding: 2px 8px;
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-muted);
    font-size: 0.8em;
    font-weight: 500;
    cursor: pointer;
    transition: all 0.15s;
  }
  .status-btn:hover { background-color: var(--bg-hover); color: var(--fg-primary); }
  .agents-btn.waiting { color: var(--intent-warning, #d4a017); font-weight: 600; }
  .agents-btn.working { color: var(--intent-success, #2e9e5b); }
</style>
