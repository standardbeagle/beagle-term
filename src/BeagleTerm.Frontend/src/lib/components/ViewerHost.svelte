<script lang="ts">
  /**
   * The pane a `viewer` desktop process shows: an empty element registered in the host registry
   * (agent-processes.svelte.ts), whose box OverlayStack lays the process's viewer over — the
   * BrowserHost pattern. The viewer stays mounted in OverlayStack and is never moved into this
   * element, so a split, an unsplit or a dock does not restart a video, re-read a folder, or reload
   * a PDF (an iframe reloads when it is moved in the DOM).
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
