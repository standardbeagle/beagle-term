<script lang="ts">
  /**
   * The button that brings a terminal in front of the user, on whatever desktop it is or on this one when it is on none
   * (show-terminal.ts in the window, plan-shell.ts for both). When the window cannot, it says why beside itself instead of doing nothing.
   */
  import { planShell } from '$lib/stores/plan-shell';

  interface Props {
    processId: string;
    /** The panel's own way to show it, which also closes the panel; false when it could not. */
    onShow: () => boolean;
    label: string;
    /** What it is called for a screen reader; begins with `label`. */
    ariaLabel?: string;
    /** The one filled button of the view. */
    primary?: boolean;
  }

  let { processId, onShow, label, ariaLabel, primary = false }: Props = $props();

  let problem = $state<string | null>(null);
  let busy = $state(false);

  async function press() {
    if (busy) return;
    busy = true;
    problem = null;
    try {
      problem = await planShell.pressShowTerminal(processId, onShow);
    } finally {
      busy = false;
    }
  }
</script>

<button type="button" class="act" class:primary data-testid="show-terminal" aria-label={ariaLabel ?? label}
  disabled={busy} onclick={() => void press()}>{label}</button>
{#if problem}<span class="problem" role="status">{problem}</span>{/if}

<style>
  .act {
    flex: none;
    background: none;
    border: 1px solid var(--border-strong);
    border-radius: 4px;
    color: var(--text-primary);
    cursor: pointer;
    font: inherit;
    padding: 1px 8px;
  }

  .act:hover:not(:disabled) {
    background: var(--surface-hover);
  }

  .act:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }

  .act.primary {
    padding: 5px 14px;
    background: var(--accent-orange);
    border-color: var(--accent-orange);
    color: var(--surface-base);
    font-weight: 600;
  }

  .act.primary:hover:not(:disabled) {
    background: color-mix(in srgb, var(--accent-orange) 85%, var(--text-primary));
  }

  .problem {
    color: var(--text-muted);
    font-size: var(--fs-meta);
  }
</style>
