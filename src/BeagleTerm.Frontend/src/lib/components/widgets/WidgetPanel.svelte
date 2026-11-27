<script lang="ts">
  import WidgetRenderer from './WidgetRenderer.svelte';
  import { repoLabel, type WidgetPanel } from '$lib/stores/widget-panels.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { panelKinds, type PanelArgs } from '$lib/stores/widget-panel-kinds.svelte';

  interface Props {
    panel: WidgetPanel;
    onDisconnect: (panelId: string) => void;
    onReconnect: (panelId: string) => void;
    onClose: (panelId: string) => void;
    /** Applies a payload the widget fetched itself. The panel owns `data`, not the widget. */
    onData: (panelId: string, data: Record<string, unknown>) => void;
    /** Open a file on the panel's host, through its owner process. */
    onOpen?: (panelId: string, path: string, line?: number) => void;
    /** Open another panel on the same binding. */
    onSpawn?: (panelId: string, kind: string, args: PanelArgs | null) => void;
  }

  let { panel, onDisconnect, onReconnect, onClose, onData, onOpen, onSpawn }: Props = $props();

  const kindLabel = $derived(panelKinds.titleOf(panel.kind));

  const repo = $derived(repoLabel(panel.target.repoPath));

  // Host label, so two panels on same-named repos on different machines are distinguishable.
  // Local sessions get no prefix — naming the local host adds noise to the common case.
  const host = $derived.by(() => {
    const sm = sessionManagerStore.getSessionManager(panel.target.sessionManagerId);
    if (!sm || sm.connectionKind === 'local') return null;
    return sm.connectionUri ?? sm.connectionKind;
  });

  // The full binding, spelled out. The title is deliberately short, so the tooltip is the place
  // that answers "which repo on which host is this actually talking to".
  const boundTo = $derived(
    `${panel.kind} · ${panel.target.repoPath}${host ? ` on ${host}` : ''}`
  );
</script>

<section
  class="widget-panel"
  class:frozen={!panel.connected}
  aria-label={boundTo}
>
  <header class="panel-header">
    <div class="panel-identity" title={boundTo}>
      <span class="panel-kind">{kindLabel}</span>
      <span class="panel-repo">{repo}</span>
      {#if host}<span class="panel-host">{host}</span>{/if}
    </div>

    <div class="panel-status" aria-live="polite">
      {#if !panel.connected}
        <span class="badge frozen-badge">
          {panel.stale ? 'frozen · repo changed' : 'frozen'}
        </span>
      {:else if panel.loadError}
        <span class="badge error-badge" title={panel.loadError}>could not load</span>
      {/if}
    </div>

    <div class="panel-controls">
      <!--
        Disconnect and Close are deliberately separate. Disconnect stops this panel talking to the
        repository but keeps what it last showed; Close removes the panel. Folding them together
        would mean the only way to stop the traffic is to lose the view.
      -->
      {#if panel.connected && panel.loadError}
        <button
          type="button"
          class="panel-btn reconnect"
          title="Retry loading {panel.target.repoPath}"
          aria-label="Retry panel"
          onclick={() => onReconnect(panel.id)}
        >↻</button>
      {/if}
      {#if panel.connected}
        <button
          type="button"
          class="panel-btn"
          title="Disconnect — stop querying {panel.target.repoPath}, keep the current contents"
          aria-label="Disconnect panel"
          onclick={() => onDisconnect(panel.id)}
        >⏸</button>
      {:else}
        <button
          type="button"
          class="panel-btn reconnect"
          title="Reconnect to {panel.target.repoPath}"
          aria-label="Reconnect panel"
          onclick={() => onReconnect(panel.id)}
        >▶</button>
      {/if}
      <button
        type="button"
        class="panel-btn close"
        title="Close this panel"
        aria-label="Close panel"
        onclick={() => onClose(panel.id)}
      >✕</button>
    </div>
  </header>

  <div class="panel-body">
    <WidgetRenderer
      widget={{ kind: panel.kind, data: panel.data }}
      client={panel.client}
      connected={panel.connected}
      onData={(data) => onData(panel.id, data)}
      onOpen={onOpen ? (path, line) => onOpen(panel.id, path, line) : undefined}
      onSpawn={onSpawn ? (kind, args) => onSpawn(panel.id, kind, args) : undefined}
    />
  </div>
</section>

<style>
  .widget-panel {
    display: flex;
    flex-direction: column;
    min-width: 0;
    border: 1px solid var(--border-color, #444);
    border-radius: 6px;
    background: var(--surface-overlay, #1b1b1b);
    overflow: hidden;
  }

  /* Frozen is a visible state, not a silent one: a panel showing stale data must look different
     from one that is live, or the user cannot tell the repo has stopped being watched. */
  .widget-panel.frozen {
    border-style: dashed;
    opacity: 0.82;
  }

  .panel-header {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 4px 6px 4px 10px;
    border-bottom: 1px solid var(--border-color, #444);
    background: var(--surface-raised, #232323);
  }

  .panel-identity {
    display: flex;
    align-items: baseline;
    gap: 6px;
    min-width: 0;
    flex: 1;
  }

  .panel-kind {
    font-size: 0.72rem;
    text-transform: uppercase;
    letter-spacing: 0.04em;
    color: var(--text-muted, #999);
    flex-shrink: 0;
  }

  .panel-repo {
    font-weight: 600;
    font-size: 0.85rem;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .panel-host {
    font-size: 0.72rem;
    color: var(--text-muted, #999);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .panel-status {
    flex-shrink: 0;
  }

  .badge {
    font-size: 0.68rem;
    padding: 1px 6px;
    border-radius: 999px;
    white-space: nowrap;
  }

  .error-badge {
    background: color-mix(in srgb, var(--intent-error, #e06c6c) 15%, transparent);
    color: var(--intent-error, #e06c6c);
  }

  .frozen-badge {
    background: var(--intent-warning-bg, #3a3320);
    color: var(--intent-warning, #d8b25c);
  }

  .panel-controls {
    display: flex;
    gap: 2px;
    flex-shrink: 0;
  }

  .panel-btn {
    background: none;
    border: none;
    color: var(--text-muted, #999);
    cursor: pointer;
    padding: 2px 6px;
    border-radius: 4px;
    font-size: 0.8rem;
    line-height: 1;
  }

  .panel-btn:hover {
    background: var(--bg-hover, #333);
    color: var(--text-primary, #eee);
  }

  .panel-btn.close:hover {
    color: var(--intent-error, #e06c6c);
  }

  .panel-btn.reconnect:hover {
    color: var(--intent-success, #6cc96c);
  }

  .panel-body {
    padding: 8px 10px;
    overflow: auto;
    min-height: 0;
  }
</style>
