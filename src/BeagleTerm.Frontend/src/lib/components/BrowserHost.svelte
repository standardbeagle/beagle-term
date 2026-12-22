<script lang="ts">
  /**
   * The pane a `browser` desktop process shows: an empty element offered to the panel's page, which
   * OverlayStack moves in while this is mounted — the AgentHost pattern, through the same host
   * registry (agent-processes.svelte.ts). The page itself stays mounted in OverlayStack, so a split,
   * an unsplit or a dock never reloads it.
   *
   * With no page behind it (its address is still being proxied, or could not be) it says so, with
   * the Close a tab has; never removed on its own, since "not loaded yet" and "gone" look the same
   * from here. While the panel is shown as a modal, the pane holds its place and offers it back.
   */
  import { agentProcesses } from '$lib/stores/agent-processes.svelte';
  import { browserPanelStore } from '$lib/stores/browser-panels.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { closeActFor } from '$lib/stores/process-close';

  interface Props {
    processId: string;
    desktopId?: string;
  }

  let { processId, desktopId }: Props = $props();

  let el: HTMLDivElement | undefined = $state();

  $effect(() => {
    if (!el) return;
    return agentProcesses.registerHost(processId, el);
  });

  const page = $derived(browserPanelStore.get(processId));
  const address = $derived(desktopStore.desktops.find((d) => d.id === desktopId)
    ?.processes.find((p) => p.id === processId)?.command ?? '');
</script>

<div class="browser-host" data-testid="browser-host" data-process-id={processId} bind:this={el}>
  {#if !page}
    <div class="browser-missing" data-testid="browser-missing">
      <p>Loading {address || 'the page'}…</p>
      <p class="hint">If its server is not running, the page cannot be shown. Close it, or start the server and reload.</p>
      <button
        type="button"
        data-panel-close
        onclick={() => { if (desktopId) closeActFor(desktopId, processId)?.run(); }}
      >Close</button>
    </div>
  {:else if page.modal}
    <div class="browser-missing" data-testid="browser-modal-placeholder">
      <p>{page.title || page.url} is shown over the desktop.</p>
      <button type="button" onclick={() => browserPanelStore.setModal(processId, false)}>Show it here</button>
    </div>
  {/if}
</div>

<style>
  .browser-host {
    flex: 1;
    min-height: 0;
    min-width: 0;
    height: 100%;
    display: flex;
    flex-direction: column;
    overflow: hidden;
  }

  .browser-missing {
    margin: auto;
    padding: 0 12px;
    text-align: center;
    color: var(--fg-muted);
    font-size: calc(12 * var(--px));
  }

  .browser-missing p {
    margin: 0 0 4px;
  }

  .browser-missing .hint {
    font-size: calc(11 * var(--px));
    opacity: 0.8;
  }

  .browser-missing button {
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
