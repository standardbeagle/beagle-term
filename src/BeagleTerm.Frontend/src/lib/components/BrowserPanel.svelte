<script lang="ts">
  import { onMount } from 'svelte';
  import { browserPanelStore, type BrowserPanel } from '$lib/stores/browser-panels.svelte';
  import { createBridgeClient, normalizeBrowserAddress } from '$lib/utils/browser-bridge-client';
  import { openPage } from '$lib/stores/browser-open';
  import PaneControls from './PaneControls.svelte';
  import { paneTabs } from '$lib/stores/pane-tabs.svelte';
  import { servedPageLinks } from '$lib/stores/served-page-links.svelte';

  interface Props {
    panel: BrowserPanel;
    /** The desktop whose process the panel is: its placement controls act there. */
    desktopId?: string;
    onClose: (panelId: string) => void;
  }

  let { panel, desktopId, onClose }: Props = $props();

  // The panel's modal presentation, for the shared placement controls.
  const modal = {
    get active() { return panel.modal; },
    set(on: boolean) { browserPanelStore.setModal(panel.id, on); }
  };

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
    const url = normalizeBrowserAddress(draft);
    if (!url) return;
    try {
      await browserPanelStore.navigate(panel.id, url);
    } catch (err) {
      panel.error = err instanceof Error ? err.message : String(err);
    }
  }

  /**
   * Hands the page to the user's own browser: the panel's CURRENT address (`panel.url` follows every
   * navigation the page reports), never the one it opened with. An explicit target, so the
   * "Open web pages in" setting does not send it back to a panel; `browser:openExternal` checks it
   * (http/https only). An address already rewritten onto a forwarded local port is handed over as is
   * — the forward is on this machine, so the system browser reaches it too. The panel stays open:
   * the user may still want it, and closing is one more click away; a failure is a toast.
   */
  function openInSystemBrowser() {
    void openPage({ url: panel.url, target: 'system' });
  }

  async function step(cmd: 'back' | 'forward' | 'reload') {
    try {
      await browserPanelStore.execute({ panelId: panel.id, cmd });
    } catch {
      /* the page was not ready; the button simply does nothing */
    }
  }
  // Folded into a pane as a tab (pane-tabs): its tab carries Move and ×.
  const asTab = $derived(!!desktopId && paneTabs.isFolded(desktopId, panel.id) && !panel.modal);
</script>

<section class="browser-panel" class:modal={panel.modal} data-testid="browser-panel" data-panel-id={panel.id} aria-label={`Browser: ${panel.title || panel.url}`}>
  <header class="bar pane-reveal-host">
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
    <button
      type="button"
      class="open-external"
      title="Open in system browser"
      aria-label="Open in system browser"
      onclick={openInSystemBrowser}
    >
      <svg viewBox="0 0 16 16" width="14" height="14" aria-hidden="true" focusable="false">
        <path d="M9 2h5v5M14 2 7.5 8.5M12 9.5V13a1 1 0 0 1-1 1H3a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1h3.5"
          fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" />
      </svg>
    </button>
    {#if servedPageLinks.get(panel.id)}
      <!-- A served local HTML page (served-html.ts): its source is the file, not what the page shows. -->
      <button type="button" class="view-source" title="Show the page's HTML source" data-testid="browser-panel-source"
        onclick={() => servedPageLinks.viewSource(panel.id)}>Source</button>
    {/if}
    <!-- A page that is a pane's tab is moved and closed from its tab (Move, ×): no second set here. -->
    {#if desktopId && !asTab}<PaneControls {desktopId} processId={panel.id} {modal} />{/if}
    <!-- A press on ✕ does not focus the pane first (the slot's pointerdown): the focus stays where
         the user had it, so closing the page changes nothing else on screen. -->
    {#if !asTab}<button data-panel-close type="button" title="Close panel" aria-label="Close panel" data-testid="browser-panel-close"
      onpointerdown={(e) => e.stopPropagation()} onclick={() => onClose(panel.id)}>✕</button>{/if}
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
  /* Fills whatever holds it: a pane, the modal, or the park (hidden, still laid out). */
  .browser-panel {
    flex: 1;
    container: browser-panel / inline-size;
    width: 100%;
    height: 100%;
    box-sizing: border-box;
    display: flex;
    flex-direction: column;
    min-height: 0;
    min-width: 0;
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
  .open-external {
    display: inline-flex;
    align-items: center;
    align-self: stretch;
  }
  form {
    flex: 1;
    min-width: 0;
    display: flex;
  }
  /* In a narrow pane the address takes a row of its own under the buttons: squeezed between them it shows nothing. */
  @container browser-panel (max-width: 420px) {
    .bar {
      flex-wrap: wrap;
      gap: 4px 2px;
    }
    /* Closer together, so that the close button stays in their row. */
    .bar button {
      padding-inline: 4px;
    }
    .open-external {
      margin-left: auto;
    }
    form {
      order: 1;
      flex-basis: 100%;
    }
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
    color: var(--intent-error, #f66);
    font-size: calc(12 * var(--px));
  }
  .page {
    flex: 1;
    width: 100%;
    border: 0;
    /* The colour behind a page that paints none, in the page's own light or dark: white behind a page that turned
       dark left its light text unreadable. */
    background: Canvas;
  }
</style>
