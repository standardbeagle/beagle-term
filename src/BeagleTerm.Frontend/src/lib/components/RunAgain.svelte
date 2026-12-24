<script lang="ts">
  /**
   * "Run it again" on the note of a shell that was reopened after a restart of the computer: types the line of the
   * program that ran in it, at the user's press only. Shown while the shell is open. The daemon types it at an empty
   * prompt only; when it did not, the button stays and says why.
   */
  import { desktopStore } from '$lib/stores/desktop.svelte';

  interface Props { executionId: string; line: string }
  let { executionId, line }: Props = $props();
  let asking = $state(false);
  let notTyped = $state<string | null>(null);

  async function run() {
    if (asking) return;
    asking = true;
    notTyped = null;
    try { notTyped = await desktopStore.runAgain(executionId); }
    finally { asking = false; }
  }
</script>

<button type="button" class="run-again" data-testid="run-again" title={`Types: ${line}`}
  disabled={asking} onclick={run}>Run it again</button>
{#if notTyped}<span class="not-typed" role="status" data-testid="run-again-refused">{notTyped}</span>{/if}

<style>
  .run-again {
    margin-left: 8px;
    padding: 0 8px;
    height: 18px;
    font-size: calc(11 * var(--px));
    color: var(--fg-primary);
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    cursor: pointer;
  }

  .not-typed { margin-left: 8px; }
  .run-again:hover { border-color: var(--accent); }
  .run-again:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
</style>
