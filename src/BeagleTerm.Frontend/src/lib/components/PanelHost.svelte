<script lang="ts">
  /**
   * A `panel` process's pane: a panel peeled out of its pane's tab group (model `pane-tabs`), drawn to the
   * pane's every edge under ONE bar (its title, where it came from, Back as a tab, ×; the bar drags the pane —
   * Terminal draws no pane title above it), with one way back — Back as a tab, which makes it a tab of the pane it came from again, in
   * front (pane-tab-peel.ts). Its × is the process's ordinary Close, which closes the panel (process-state): one
   * press, nothing asked — a panel holds no work of its own.
   *
   * A panel not listed (yet) says so instead of vanishing: after a reload its program's surfaces arrive a moment
   * after the layout, and a program that has ended leaves its panel to its own ×.
   */
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { resolvePanelView } from '$lib/stores/panel-views.svelte';
  import { isFromSidePanel, putBack, putBackRefusal } from '$lib/stores/pane-tab-peel';
  import TileMoveButton from './TileMoveButton.svelte';
  import { closeActFor } from '$lib/stores/process-close';
  import { dockStore } from '$lib/stores/dock.svelte';
  import { closePanel } from '$lib/utils/panel-close';
  import { processHeaderName } from '$lib/stores/pane-header';
  import { processDrag } from '$lib/stores/process-drag-live';
  import SurfaceCard from './surfaces/SurfaceCard.svelte';
  import PostCard from './posts/PostCard.svelte';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import WidgetPanelView from './widgets/WidgetPanelView.svelte';

  interface Props {
    processId: string;
  }

  let { processId }: Props = $props();

  const proc = $derived(desktopStore.desktops.flatMap((d) => d.processes).find((p) => p.id === processId));
  const view = $derived(proc?.command ? resolvePanelView(proc.command, desktopStore.desktops.map((d) => d.id)) : null);
  /** Where a post's editor and viewer open; none where no manager is mounted (a unit test). */
  const overlays = (() => {
    try { return getOverlayManager(); } catch { return undefined; }
  })();
  const fromSide = $derived(isFromSidePanel(processId));
  let refused = $state<string | null>(null);
  const refusal = $derived(proc ? putBackRefusal(processId) : 'This is not a panel.');
  const desktopId = $derived(desktopStore.desktops.find((d) => d.processes.some((p) => p.id === processId))?.id ?? null);
  function close() {
    const d = desktopId;
    if (d) closePanel({ close: () => closeActFor(d, processId)?.run() });
  }
  const hostDocked = $derived.by(() => {
    const host = proc?.panelHostProcessId;
    const d = host ? desktopStore.desktops.find((x) => x.processes.some((p) => p.id === host)) : undefined;
    return !!(d && host && dockStore.isDocked(d.id, host));
  });
  const hostName = $derived.by(() => {
    const host = proc?.panelHostProcessId;
    const p = host ? desktopStore.desktops.flatMap((d) => d.processes).find((x) => x.id === host) : undefined;
    return p ? (p.cliRole === 'cli' ? 'the console' : processHeaderName(p)) : null;
  });
</script>

<div class="panel-host" data-testid="panel-host" data-process-id={processId} data-tab-key={proc?.command ?? ''}>
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div class="bar" data-testid="panel-host-bar"
    onpointerdown={(e) => {
      if ((e.target as HTMLElement).closest('button') || !desktopId) return;
      processDrag.press(e, desktopId, processId, { el: e.currentTarget as HTMLElement });
    }}>
    <span class="glyph" aria-hidden="true">{view?.kind === 'widget' ? '◫' : '▦'}</span>
    <span class="title">{view?.title ?? proc?.name ?? 'Panel'}</span>
    <span class="from" data-testid="panel-host-from">{hostName && !fromSide
      ? (hostDocked ? `· from ${hostName} (on the dock)` : `· from ${hostName}`)
      : ''}</span>
    <button type="button" class="back" data-testid="panel-put-back" disabled={!!refusal}
      title={refusal ?? (fromSide ? 'Put it back into the side panel' : `Make it a tab of ${hostName} again, beside its command line${hostDocked ? ` (brings ${hostName} back from the dock)` : ''}`)}
      onclick={() => putBack(processId)}>⇲ {fromSide ? 'Back to the side panel' : hostDocked ? `Bring back ${hostName}` : `Back into ${hostName ?? 'its command'}`}</button>
    <TileMoveButton {processId} />
    <button type="button" class="x" data-panel-close data-testid="panel-host-close" title="Close this panel"
      aria-label="Close this panel" onclick={close}>×</button>
  </div>
  <div class="body">
    {#if view?.kind === 'surface'}
      <SurfaceCard surface={view.surface} fill />
    {:else if view?.kind === 'post'}
      {#if refused}<p class="refused" role="alert">{refused}</p>{/if}
      {#key view.key}
        <PostCard post={view.post} live={view.live} {overlays} onError={(why) => (refused = why)} onDismissed={close} />
      {/key}
    {:else if view?.kind === 'widget'}
      {#key view.panel.id}<WidgetPanelView desktopId={view.desktopId} panel={view.panel} fill />{/key}
    {:else}
      <div class="missing" role="status" data-testid="panel-host-missing">
        {proc?.name ?? 'This panel'} is not listed by its program right now. It shows here again when it is; × closes it.
      </div>
    {/if}
  </div>
</div>

<style>
  .panel-host {
    flex: 1 1 auto;
    min-height: 0;
    display: flex;
    flex-direction: column;
    height: 100%;
  }
  .bar {
    flex: none;
    display: flex;
    align-items: center;
    gap: 8px;
    min-height: 28px;
    padding: 0 6px 0 10px;
    border-bottom: 1px solid var(--border-color);
    background: var(--bg-secondary);
    font-size: calc(12 * var(--px));
    color: var(--fg-muted);
    cursor: grab;
    touch-action: none;
  }
  .glyph {
    font-family: var(--font-mono);
    font-size: calc(11 * var(--px));
  }
  /* One line at every width: where it came from gives way first, then the title, then the words of the way back; never Move or ×. */
  .title {
    flex: 0 100 auto;
    min-width: 48px;
    max-width: 50%;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--fg-primary);
    font-weight: 600;
  }
  .from {
    flex: 1 10000 auto;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .bar button {
    background: var(--bg-secondary);
    color: var(--fg-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 1px 8px;
    font: inherit;
    font-size: calc(11 * var(--px));
    cursor: pointer;
    white-space: nowrap;
  }
  .bar .back {
    flex: 0 1 auto;
    min-width: 28px;
    overflow: hidden;
    text-overflow: ellipsis;
  }
  .bar .x {
    flex: none;
    border: none;
    background: transparent;
    font-size: calc(13 * var(--px));
    padding: 0 6px;
  }
  .bar button:disabled {
    opacity: 0.5;
    cursor: default;
  }
  .body {
    flex: 1 1 auto;
    min-height: 0;
    display: flex;
    flex-direction: column;
  }
  .refused {
    margin: 0;
    padding: 6px 12px;
    color: var(--accent-red);
    font-size: calc(12 * var(--px));
  }
  .missing {
    padding: 12px;
    color: var(--fg-muted);
    font-size: calc(12 * var(--px));
  }
</style>
