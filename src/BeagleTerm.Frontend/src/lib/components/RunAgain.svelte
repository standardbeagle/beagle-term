<script lang="ts">
  /**
   * "Run it again" on the note of a shell that was reopened after a restart of the computer: types the line of the
   * program that ran in it, at the user's press only. Shown while the shell is open.
   */
  import { desktopStore } from '$lib/stores/desktop.svelte';

  interface Props { executionId: string; line: string }
  let { executionId, line }: Props = $props();
</script>

<button type="button" class="run-again" data-testid="run-again" title={`Types: ${line}`}
  onclick={() => desktopStore.runAgain(executionId)}>Run it again</button>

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

  .run-again:hover { border-color: var(--accent); }
  .run-again:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
</style>
