<script lang="ts">
  import { onMount } from 'svelte';
  import { browserPanelStore, type BrowserPanel } from '$lib/stores/browser-panels.svelte';
  import { createBridgeClient, normalizeBrowserAddress } from '$lib/utils/browser-bridge-client';
  import { openPage } from '$lib/stores/browser-open';
  import PaneControls from './PaneControls.svelte';
  import { paneTabs } from '$lib/stores/pane-tabs.svelte';
  import { servedPageLinks } from '$lib/stores/served-page-links.svelte';
  import { pressedInFrame } from '$lib/utils/press-in-frame';
  import { detectMotionEngine } from '$lib/utils/motion-engine';
  import { browserClipboard, clipboardRead, type ClipboardRead } from '$lib/stores/browser-clipboard.svelte';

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
      const read = clipboardRead(e.data);
      if (read) {
        void answerRead(read, e.source as Window, e.origin);
        return;
      }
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
      browserClipboard.forget(panel.id);
    };
  });

  /**
   * The page wants to read the clipboard. The answer is addressed to the origin that asked, so a page that took its place
   * meanwhile does not get it.
   */
  async function answerRead(read: ClipboardRead, page: Window, origin: string) {
    const text = await browserClipboard.read(panel, origin, read.pressed, () => {
      if (!userIsInPage()) throw new Error('The user is not in the page');
      return navigator.clipboard.readText();
    });
    page.postMessage({ __bt: 1, clipboard: read.ask, ...(text === null ? { refused: true } : { text }) }, origin);
  }

  // What userIsInPage goes by (press-in-frame.ts).
  const pressUnsure = detectMotionEngine(navigator.userAgent) === 'webkit';
  let mouseCameAt: number | null = null;
  let ownPressAt = -Infinity;
  let otherFrameAt = -Infinity;
  const noteOwnPress = () => { ownPressAt = performance.now(); };
  /** A press there can come before the next look at the focus. */
  let mouseInOtherFrame = false;
  const noteMouse = (e: PointerEvent) => {
    if (mouseInOtherFrame) otherFrameAt = performance.now();
    mouseInOtherFrame = e.target !== frame && e.target instanceof HTMLIFrameElement;
  };
  const noteOtherFrame = () => {
    const focused = document.activeElement;
    if (mouseInOtherFrame || (focused !== frame && focused instanceof HTMLIFrameElement)) otherFrameAt = performance.now();
  };
  // No event says that the focus went from one frame to another.
  $effect(() => {
    const timer = setInterval(noteOtherFrame, 1000);
    return () => clearInterval(timer);
  });

  /** The user has just pressed something in the page. The page's own word for it is none. */
  function userIsInPage(): boolean {
    noteOtherFrame();
    return !!frame && document.activeElement === frame && document.hasFocus() && navigator.userActivation.isActive
      && pressedInFrame(performance.now(), { pressUnsure, mouseCameAt, ownPressAt, otherFrameAt });
  }

  const ask = $derived(browserClipboard.ask(panel.id));
  const asking = $derived(ask && ask.state !== 'allowed' ? ask.site : null);
  /** A bar can come, or change, under a press that was meant for something else: its button waits a moment. */
  const BUTTON_AFTER_MS = 600;
  function afterAMoment(shown: () => unknown) {
    let ready = $state(false);
    $effect(() => {
      if (!shown()) return;
      const timer = setTimeout(() => (ready = true), BUTTON_AFTER_MS);
      return () => {
        clearTimeout(timer);
        ready = false;
      };
    });
    return { get ready() { return ready; } };
  }
  const allowButton = afterAMoment(() => asking);
  const outsideButton = afterAMoment(() => panel.wantsWindow);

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

<svelte:window onkeydowncapture={noteOwnPress} onpointerdowncapture={noteOwnPress} onpointerovercapture={noteMouse} />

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
  <!-- The clipboard's bar is the topmost: nothing a page can bring up moves its button. -->
  {#if ask}
    <div class="page-bar" role="status" data-testid="browser-clipboard-bar">
      <span class="page-bar-text">
        {#if ask.state === 'allowed'}
          <strong>{ask.site}</strong> may read your clipboard now. Press Paste in the page again.
        {:else if ask.state === 'not-saved'}
          Your choice for <strong>{ask.site}</strong> couldn't be saved. Try again.
        {:else}
          <strong>{ask.site}</strong> tried to read your clipboard, and was not allowed to. Ctrl+V always works.
        {/if}
      </span>
      {#if asking}
        <button type="button" data-testid="browser-clipboard-allow" disabled={!allowButton.ready}
          title="Settings > General > Browser lists the sites you allowed" onclick={() => browserClipboard.allow(panel.id, asking)}>Allow for this site</button>
      {/if}
      <button data-panel-close type="button" aria-label={asking ? 'Not now' : 'Close'} title={asking ? 'Not now' : 'Close'}
        data-testid="browser-clipboard-close" onclick={() => browserClipboard.closeBar(panel.id)}>✕</button>
    </div>
  {/if}
  {#if panel.error}
    <p class="error" role="alert">{panel.error}</p>
  {/if}
  {#if panel.wantsWindow}
    <div class="page-bar" role="status" data-testid="browser-window-bar">
      <span class="page-bar-text">This page asked for a window of its own, which a panel can't give it. Some sign-ins need one.</span>
      <button type="button" disabled={!outsideButton.ready} onclick={openInSystemBrowser}>Open in system browser</button>
      <button data-panel-close type="button" aria-label="Close" title="Close" onclick={() => { panel.wantsWindow = false; }}>✕</button>
    </div>
  {/if}
  <!-- Copying, on a press in the page, is the page's own. Reading the clipboard is never given here: browser-clipboard.svelte.ts.
       No popups: one is a window of its own, which neither `allow` nor the bridge reaches. A link that opens one opens in the panel. -->
  {#key panel.reload}
    <iframe
      bind:this={frame}
      class="page"
      title={panel.title || panel.url}
      src={panel.proxyUrl}
      sandbox="allow-scripts allow-same-origin allow-forms allow-modals allow-downloads"
      allow="clipboard-write"
      onpointerenter={() => { mouseCameAt = performance.now(); }}
      onpointerleave={() => { mouseCameAt = null; }}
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
  .page-bar {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 4px 8px;
    padding: 4px 8px;
    border-bottom: 1px solid var(--border-color, #3a3a3a);
    font-size: calc(12 * var(--px));
  }
  .page-bar-text {
    flex: 1 1 200px;
    min-width: 0;
    /* Whole, never cut: the end of a long address says whose it is. */
    overflow-wrap: anywhere;
  }
  .page-bar button {
    background: transparent;
    border: 1px solid var(--border-color, #3a3a3a);
    color: inherit;
    cursor: pointer;
    border-radius: 4px;
    padding: 2px 8px;
    font: inherit;
  }
  .page-bar button:disabled {
    cursor: default;
    opacity: 0.6;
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
