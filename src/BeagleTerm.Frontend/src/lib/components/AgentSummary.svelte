<script lang="ts">
  /**
   * How many terminals are working, across every desktop and host (`N working`): the status bar's second global
   * count, after the needs-you one (QuestionsPill). Clicking opens the go-to overlay filtered to them. Shows
   * nothing while nothing works, so it only takes space when there is something to look at.
   */
  import type { Desktop } from '$lib/types/desktop';
  import { gotoLookups } from '$lib/utils/goto-lookups';
  import { buildGotoEntries, countByState, type GotoState } from '$lib/utils/goto-entries';

  interface Props {
    desktops: Desktop[];
    activeDesktopId: string | null;
    onOpen: (states: GotoState[]) => void;
  }

  let { desktops, activeDesktopId, onOpen }: Props = $props();

  const lookups = gotoLookups();
  const entries = $derived(buildGotoEntries(desktops, activeDesktopId, lookups));
  const counts = $derived(countByState(entries));
</script>

<!-- Needs-you is the one global count beside this (QuestionsPill), which counts every question, not only terminals. -->
{#if counts.working > 0}
  <button
    type="button"
    class="status-btn agents-btn working"
    data-testid="working-count"
    title="Terminals that are working"
    onclick={() => onOpen(['working'])}
  >
    {counts.working} working
  </button>
{/if}

<style>
  /* Same look as the status bar's other buttons (those rules are scoped to App.svelte). */
  .status-btn {
    padding: 2px 8px;
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-muted);
    font-family: inherit;
    font-size: 0.8em;
    font-weight: 500;
    cursor: pointer;
    transition: all 0.15s;
  }
  .status-btn:hover { background-color: var(--bg-hover); color: var(--fg-primary); }
  /* Working is never green (green is done) and never link blue: the plain secondary text colour. */
  .agents-btn.working { color: var(--fg-secondary); border-color: transparent; }
</style>
