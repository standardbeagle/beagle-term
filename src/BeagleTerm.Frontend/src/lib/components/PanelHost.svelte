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
  import { movePanel, panelMoveTargets, putBack, putBackRefusal } from '$lib/stores/pane-tab-peel';
  import { portal } from '$lib/actions/portal';
  import ContextMenu, { type ContextMenuItem } from './ContextMenu.svelte';
  import { closeActFor } from '$lib/stores/process-close';
  import { dockStore } from '$lib/stores/dock.svelte';
  import { closePanel } from '$lib/utils/panel-close';
  import { processHeaderName } from '$lib/stores/pane-header';
  import { processDrag } from '$lib/stores/process-drag-live';
  import SurfaceCard from './surfaces/SurfaceCard.svelte';
  import WidgetPanelView from './widgets/WidgetPanelView.svelte';

  interface Props {
    processId: string;
  }

  let { processId }: Props = $props();

  const proc = $derived(desktopStore.desktops.flatMap((d) => d.processes).find((p) => p.id === processId));
  const view = $derived(proc?.command ? resolvePanelView(proc.command, desktopStore.desktops.map((d) => d.id)) : null);
  const refusal = $derived(proc ? putBackRefusal(processId) : 'This is not a panel.');
  const desktopId = $derived(desktopStore.desktops.find((d) => d.processes.some((p) => p.id === processId))?.id ?? null);
  function close() {
    const d = desktopId;
    if (d) closePanel({ close: () => closeActFor(d, processId)?.run() });
  }
  let menu = $state<{ x: number; y: number } | null>(null);
  const moves = $derived<ContextMenuItem[]>(menu
    ? panelMoveTargets(processId).map((t) => ({ label: t.label, testId: `panel-move-${t.id.split(':')[0]}`, action: () => movePanel(processId, t.id) }))
    : []);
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
    <span class="from" data-testid="panel-host-from">{hostName
      ? (hostDocked ? `· from ${hostName}, now on the dock` : `· from ${hostName}`)
      : ''}</span>
    <button type="button" data-testid="panel-put-back" disabled={!!refusal}
      title={refusal ?? `Make it a tab of ${hostName} again, beside its command line${hostDocked ? ` (brings ${hostName} back from the dock)` : ''}`}
      onclick={() => putBack(processId)}>⇲ {hostDocked ? `Rejoin ${hostName} from the dock` : `Back into ${hostName ?? 'its command'}`}</button>
    <button type="button" data-testid="panel-move" title="Move this panel to the dock or another desktop"
      onclick={(e) => { const r = e.currentTarget.getBoundingClientRect(); menu = { x: r.left, y: r.bottom + 2 }; }}>⇱ Move</button>
    <button type="button" class="x" data-panel-close data-testid="panel-host-close" title="Close this panel"
      aria-label="Close this panel" onclick={close}>×</button>
  </div>
  <div class="body">
    {#if view?.kind === 'surface'}
      <SurfaceCard surface={view.surface} fill />
    {:else if view?.kind === 'widget'}
      <WidgetPanelView desktopId={view.desktopId} panel={view.panel} fill />
    {:else}
      <div class="missing" role="status" data-testid="panel-host-missing">
        {proc?.name ?? 'This panel'} is not listed by its program right now. It shows here again when it is; × closes it.
      </div>
    {/if}
  </div>
</div>

{#if menu}
  <div use:portal data-testid="panel-move-menu">
    <ContextMenu items={moves} x={menu.x} y={menu.y} label="Move this panel" onClose={() => (menu = null)} />
  </div>
{/if}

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
    font-size: 12px;
    color: var(--fg-muted);
    cursor: grab;
    touch-action: none;
  }
  .glyph {
    font-family: var(--font-mono);
    font-size: 11px;
  }
  .title {
    flex: none;
    max-width: 50%;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--fg-primary);
    font-weight: 600;
  }
  .from {
    flex: 1 1 auto;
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
    font-size: 11px;
    cursor: pointer;
  }
  .bar .x {
    border: none;
    background: transparent;
    font-size: 13px;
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
  .missing {
    padding: 12px;
    color: var(--fg-muted);
    font-size: 12px;
  }
</style>
