<script lang="ts">
  /**
   * The pane an `agent` desktop process shows: an empty element offered to the process's chat,
   * whose body OverlayStack moves in while this is mounted (agent-processes.svelte.ts). It is what
   * a terminal's execution list is for a PowerShell process — the content of the pane, in the
   * main pane, the split pane, whichever the process is in.
   *
   * A process with no chat behind it (a reload whose chat has not been restored, or one that could
   * not be) says so, with the same Close a tab has. It is never removed on its own: "not restored
   * yet" and "gone" look the same from here, and deleting layout state on a failed restore is how
   * desktops eroded.
   */
  import { agentProcesses } from '$lib/stores/agent-processes.svelte';
  import { closeActFor } from '$lib/stores/process-close';
  import type { DesktopOverlayState } from '$lib/stores/desktop-overlay.svelte';

  interface Props {
    processId: string;
    desktopId?: string;
    overlay?: DesktopOverlayState;
  }

  let { processId, desktopId, overlay }: Props = $props();

  let el: HTMLDivElement | undefined = $state();

  $effect(() => {
    if (!el) return;
    return agentProcesses.registerHost(processId, el);
  });

  const attached = $derived(!!overlay?.chatForProcess(processId));
</script>

<div class="agent-host" data-testid="agent-host" data-process-id={processId} bind:this={el}>
  {#if !attached}
    <div class="agent-missing" data-testid="agent-missing">
      <p>This chat is not attached.</p>
      <p class="hint">It may still be restoring. If it does not come back, close it.</p>
      <button
        type="button"
        data-panel-close
        onclick={() => { if (desktopId) closeActFor(desktopId, processId)?.run(); }}
      >Close</button>
    </div>
  {/if}
</div>

<style>
  .agent-host {
    flex: 1;
    min-height: 0;
    min-width: 0;
    height: 100%;
    display: flex;
    flex-direction: column;
    overflow: hidden;
  }

  .agent-missing {
    margin: auto;
    text-align: center;
    color: var(--fg-muted);
    font-size: calc(12 * var(--px));
  }

  .agent-missing p {
    margin: 0 0 4px;
  }

  .agent-missing .hint {
    font-size: calc(11 * var(--px));
    opacity: 0.8;
  }

  .agent-missing button {
    margin-top: 6px;
    background: none;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: inherit;
    cursor: pointer;
    font-size: calc(11 * var(--px));
    padding: 2px 10px;
  }
</style>
