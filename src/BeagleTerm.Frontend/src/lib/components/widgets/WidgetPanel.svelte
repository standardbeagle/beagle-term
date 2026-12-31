<script lang="ts">
  import { untrack } from 'svelte';
  import WidgetRenderer from './WidgetRenderer.svelte';
  import type { WidgetPanel } from '$lib/stores/widget-panels.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { panelKinds, type PanelArgs } from '$lib/stores/widget-panel-kinds.svelte';
  import { managerConnectionKey } from '$lib/utils/connection';
  import type { PanelRead } from '$lib/utils/read-order';
  import { hostLabelOf, hostTitleOf, isThisComputer } from '$lib/utils/host-name';

  interface Props {
    panel: WidgetPanel;
    onDisconnect: (panelId: string) => void;
    onReconnect: (panelId: string) => void;
    onClose: (panelId: string) => void;
    /** Applies a payload the widget fetched itself. The panel owns `data`, not the widget. */
    onData: (panelId: string, data: Record<string, unknown>, read?: PanelRead) => void;
    /** Open a file on the panel's host, through its owner process. */
    onOpen?: (panelId: string, path: string, line?: number) => void;
    /** Open another panel on the same binding. */
    onSpawn?: (panelId: string, kind: string, args: PanelArgs | null) => void;
    /**
     * The host its owner terminal is on, for a panel that wants its connection and has no session yet (after a reload,
     * before the owner's host is back): it says `Waiting for <host>…` with Retry instead of `frozen` (Decision 7).
     */
    ownerHostKey?: string | null;
    /** That host's connect has failed: the waiting line turns red (`Could not reach <host>`). */
    ownerHostFailed?: boolean;
    /** Retry: connect the owner's host again. */
    onRetryHost?: (hostKey: string) => void;
  }

  let { panel, onDisconnect, onReconnect, onClose, onData, onOpen, onSpawn, ownerHostKey = null, ownerHostFailed = false, onRetryHost }: Props = $props();

  // An answer can arrive when this view is gone, and props read then name the panel shown in its place. So the panel
  // it is for is kept from the start; whoever draws this keys it by panel.
  const own = untrack(() => ({ id: panel.id, onData }));

  const kindLabel = $derived(panelKinds.titleOf(panel.kind));

  const subject = $derived(panelKinds.subjectOf(panel.kind, panel.target, panel.args));

  // Host label, so two panels on same-named repos on different machines are distinguishable. By THE host-name rule
  // (Decision 3), never the connection's URI. Local sessions get no prefix — naming this computer adds noise to the
  // common case.
  const hostKey = $derived.by(() => {
    const sm = sessionManagerStore.getSessionManager(panel.target.sessionManagerId);
    if (sm) return sm.connectionKind === 'local' ? null : managerConnectionKey(sm) ?? null;
    return ownerHostKey && !isThisComputer(ownerHostKey) ? ownerHostKey : null;
  });
  const host = $derived(hostKey ? hostLabelOf(hostKey) : null);

  /**
   * Waiting for its host (Decision 7): the user did not freeze it, it simply has no session yet. Muted, with Retry;
   * red only once the host's connect has failed.
   */
  const waiting = $derived(panel.wantsConnection && !panel.connected);
  const waitKey = $derived(ownerHostKey ?? 'local');
  const waitLabel = $derived(hostLabelOf(waitKey));
  const waitFailed = $derived(waiting && ownerHostFailed);

  // The full binding, spelled out. The title is deliberately short, so the tooltip is the place
  // that answers "which repo on which host is this actually talking to".
  const boundTo = $derived(
    `${panel.kind} · ${panelKinds.boundTo(panel.kind, panel.target, panel.args)}${host ? ` on ${host}` : ''}`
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
      <span class="panel-repo">{subject}</span>
      {#if host && hostKey}<span class="panel-host" title={hostTitleOf(hostKey)}>{host}</span>{/if}
    </div>

    <div class="panel-status" aria-live="polite">
      {#if waiting}
        <span class="waiting" class:failed={waitFailed} data-testid="widget-panel-waiting" title={hostTitleOf(waitKey)}>
          {waitFailed ? `Could not reach ${waitLabel}` : `Waiting for ${waitLabel}…`}
        </span>
        {#if onRetryHost}
          <button type="button" class="retry" data-testid="widget-panel-retry" onclick={() => onRetryHost?.(waitKey)}>Retry</button>
        {/if}
      {:else if !panel.connected}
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
      {#if panel.connected || waiting}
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
      <button data-panel-close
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
      onData={(data, read) => own.onData(own.id, data, read)}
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

  .waiting {
    color: var(--fg-muted);
    font-size: 0.85em;
    white-space: nowrap;
  }
  .waiting.failed { color: var(--tx-error, var(--state-fail)); }
  .retry {
    margin-left: 6px;
    padding: 0 6px;
    border: 1px solid var(--border-color, #444);
    border-radius: 3px;
    background: none;
    color: var(--fg-secondary);
    font: inherit;
    font-size: 0.85em;
    cursor: pointer;
  }
  .retry:hover { background: var(--surface-hover-scrim); }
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
