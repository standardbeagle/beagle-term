<script lang="ts">
  import { onMount } from 'svelte';
  import { browserPanelStore, type BrowserPanel } from '$lib/stores/browser-panels.svelte';
  import { createBridgeClient } from '$lib/utils/browser-bridge-client';

  interface Props {
    panel: BrowserPanel;
    onClose: (panelId: string) => void;
  }

  let { panel, onClose }: Props = $props();

  let frame = $state<HTMLIFrameElement | null>(null);
  // The text box edits a draft; the panel's own address changes only when a navigation lands.
  let draft = $state('');
  let editing = false;

  $effect(() => {
    const shown = panel.url;
    if (!editing) draft = shown;
  });

  onMount(() => {
    let destroyed = false;

    // Created once per panel. The page is only ever addressed through its own iframe window, and
    // only messages whose source is that window are believed.
    const client = createBridgeClient(
      (message) => {
        const win = frame?.contentWindow;
        if (!win) throw new Error('The panel is not showing');
        win.postMessage(message, '*');
      },
      (event) => {
        if (!destroyed) browserPanelStore.onPageEvent(panel.id, event);
      }
    );

    const onMessage = (e: MessageEvent) => {
      if (destroyed || !frame || e.source !== frame.contentWindow) return;
      client.handleMessage(e.data);
    };
    window.addEventListener('message', onMessage);
    const unregister = browserPanelStore.registerCaller(panel.id, (cmd, args, timeoutMs) =>
      client.call(cmd, args, timeoutMs)
    );

    return () => {
      destroyed = true;
      window.removeEventListener('message', onMessage);
      unregister();
      client.dispose('The panel was closed');
    };
  });

  async function go(e: Event) {
    e.preventDefault();
    editing = false;
    let url = draft.trim();
    if (!url) return;
    if (!/^[a-z][a-z0-9+.-]*:/i.test(url)) url = `http://${url}`;
    try {
      await browserPanelStore.navigate(panel.id, url);
    } catch (err) {
      panel.error = err instanceof Error ? err.message : String(err);
    }
  }

  async function step(cmd: 'back' | 'forward' | 'reload') {
    try {
      await browserPanelStore.execute({ panelId: panel.id, cmd });
    } catch {
      /* the page was not ready; the button simply does nothing */
    }
  }
</script>

<section class="browser-panel" aria-label={`Browser: ${panel.title || panel.url}`}>
  <header class="bar">
    <button type="button" title="Back" aria-label="Back" onclick={() => step('back')}>◀</button>
    <button type="button" title="Forward" aria-label="Forward" onclick={() => step('forward')}>▶</button>
    <button type="button" title="Reload" aria-label="Reload" onclick={() => step('reload')}>⟳</button>
    <form onsubmit={go}>
      <input
        class="address"
        type="text"
        spellcheck="false"
        aria-label="Address"
        bind:value={draft}
        onfocus={() => (editing = true)}
        onblur={() => (editing = false)}
      />
    </form>
    <button type="button" title="Close panel" aria-label="Close panel" onclick={() => onClose(panel.id)}>✕</button>
  </header>
  {#if panel.error}
    <p class="error" role="alert">{panel.error}</p>
  {/if}
  {#key panel.reload}
    <iframe
      bind:this={frame}
      class="page"
      title={panel.title || panel.url}
      src={panel.proxyUrl}
      sandbox="allow-scripts allow-same-origin allow-forms allow-popups allow-modals allow-downloads"
    ></iframe>
  {/key}
</section>

<style>
  .browser-panel {
    display: flex;
    flex-direction: column;
    min-height: 240px;
    border: 1px solid var(--border-color, #3a3a3a);
    border-radius: 6px;
    overflow: hidden;
    background: var(--bg-secondary, #1e1e1e);
  }
  .bar {
    display: flex;
    gap: 4px;
    padding: 4px;
    align-items: center;
    border-bottom: 1px solid var(--border-color, #3a3a3a);
  }
  .bar button {
    background: transparent;
    border: 1px solid transparent;
    color: inherit;
    cursor: pointer;
    border-radius: 4px;
    padding: 2px 8px;
  }
  .bar button:hover {
    border-color: var(--border-color, #3a3a3a);
  }
  form {
    flex: 1;
    display: flex;
  }
  .address {
    flex: 1;
    min-width: 0;
    background: var(--bg-primary, #111);
    color: inherit;
    border: 1px solid var(--border-color, #3a3a3a);
    border-radius: 4px;
    padding: 3px 8px;
    font: inherit;
  }
  .error {
    margin: 0;
    padding: 4px 8px;
    color: var(--error-color, #f66);
    font-size: 12px;
  }
  .page {
    flex: 1;
    width: 100%;
    border: 0;
    background: #fff;
  }
</style>
