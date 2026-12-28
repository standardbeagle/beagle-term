<script lang="ts">
  /**
   * One widget panel, wired to the stores: the same panel wherever it is drawn — a tab of the pane whose
   * process spawned it (PaneTabs), a panel of its own once peeled out (PanelHost), or the desktop's strip
   * when no pane of the desktop owns it (OverlayStack).
   *
   * A file the panel opens is opened through the panel's OWNER process, so the editor reads it on the host the
   * panel is bound to, not on whichever tab is in front. A provider path relative to the project is resolved
   * against the panel's root.
   */
  import { untrack } from 'svelte';
  import WidgetPanel from './WidgetPanel.svelte';
  import { widgetPanelStore, type WidgetPanel as WidgetPanelState } from '$lib/stores/widget-panels.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { projectPath } from '$lib/stores/code-intel.svelte';
  import { connectionStore, processConnectionKey } from '$lib/stores/connection.svelte';
  import { hostReconnect } from '$lib/utils/connection-summary';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';

  interface Props {
    desktopId: string;
    panel: WidgetPanelState;
    /** Drawn as a tab's body or a panel of its own: it fills the box it is given. */
    fill?: boolean;
    /** After the panel closed (the tab group forgets it). */
    onClosed?: () => void;
  }

  let { desktopId, panel, fill = false, onClosed }: Props = $props();

  // For answers that arrive when this view is gone (see WidgetPanel).
  const ownDesktopId = untrack(() => desktopId);

  const overlays = (() => {
    try {
      return getOverlayManager();
    } catch {
      return undefined;
    }
  })();

  /** The host a widget panel's owner terminal is on (its row's), for the panel's `Waiting for <host>…`. */
  const ownerHostKey = $derived.by(() => {
    const owner = panel.ownerProcessId;
    if (!owner) return null;
    for (const d of desktopStore.desktops) {
      const p = d.processes.find((x) => x.id === owner);
      if (p) return processConnectionKey(p);
    }
    return null;
  });

  function openFromPanel(path: string, line?: number): void {
    if (!overlays) return;
    overlays.openEditor(overlays.getOrCreateOverlay(desktopId), projectPath(panel.target.repoPath, path), {
      ownerProcessId: panel.ownerProcessId ?? undefined,
      line
    });
  }
</script>

<div class="widget-panel-view" class:fill data-testid="widget-panel-view" data-panel-id={panel.id}>
  <WidgetPanel
    {panel}
    {ownerHostKey}
    ownerHostFailed={connectionStore.getConnectionState(ownerHostKey ?? 'local')?.state === 'failed'}
    onRetryHost={(key) => void hostReconnect().reconnectHost(key)}
    onDisconnect={(id) => widgetPanelStore.disconnect(desktopId, id)}
    onReconnect={(id) => widgetPanelStore.reconnect(desktopId, id)}
    onClose={(id) => { widgetPanelStore.close(desktopId, id); onClosed?.(); centerFocus.request(desktopId); }}
    onData={(id, data, read) => widgetPanelStore.applyData(ownDesktopId, id, data, read)}
    onOpen={(_id, path, line) => openFromPanel(path, line)}
    onSpawn={(_id, kind, args) => widgetPanelStore.open(desktopId, kind, panel.target, args, panel.ownerProcessId)}
  />
</div>

<style>
  .widget-panel-view {
    display: contents;
  }
  .widget-panel-view.fill {
    display: flex;
    flex-direction: column;
    flex: 1 1 auto;
    min-height: 0;
    min-width: 0;
    overflow: auto;
  }
  .widget-panel-view.fill > :global(*) {
    flex: 1 1 auto;
    min-height: 0;
  }
</style>
