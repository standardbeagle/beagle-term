<script lang="ts">
  /**
   * The pane a `viewer` desktop process shows: an empty element offered to the process's viewer,
   * which OverlayStack moves in while this is mounted — the AgentHost pattern, through the same host
   * registry (agent-processes.svelte.ts). The viewer stays mounted in OverlayStack, so a split, an
   * unsplit or a dock does not restart a video or re-read a folder.
   */
  import { agentProcesses } from '$lib/stores/agent-processes.svelte';

  interface Props {
    processId: string;
  }

  let { processId }: Props = $props();

  let el: HTMLDivElement | undefined = $state();

  $effect(() => {
    if (!el) return;
    return agentProcesses.registerHost(processId, el);
  });
</script>

<div class="viewer-host" data-testid="viewer-host" data-process-id={processId} bind:this={el}></div>

<style>
  .viewer-host {
    flex: 1;
    min-height: 0;
    min-width: 0;
    height: 100%;
    display: flex;
    flex-direction: column;
    overflow: hidden;
  }
</style>
