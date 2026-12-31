<script lang="ts">
  import { portForwardStore, type ForwardEntry } from '$lib/stores/port-forward.svelte';
  import { openPage } from '$lib/stores/browser-open';
  import { getHostname } from '$lib/utils/source';

  /**
   * Port forwards and pending detections for ONE desktop's session.
   *
   * Ports are a property of the session that opened them, and a desktop's foreground session is
   * the only one whose ports the user can act on from here — so this is scoped, not global. The
   * previous UI was a single app-wide pill plus corner toasts, which pooled every session's
   * ports into one list: on a machine with a local desktop and two SSH desktops there was no way
   * to tell which host a `:3000` belonged to, and answering a toast forwarded a port from
   * whichever session happened to raise it.
   *
   * Pending detections render at the top rather than as toasts. A toast that must be answered
   * steals focus and disappears; these persist until decided, and the status-bar toggle carries
   * the count so a detection is noticeable without interrupting.
   */
  interface Props {
    /** Session whose ports these are. Undefined while the desktop is still connecting. */
    sessionManagerId: string | undefined;
    onClose: () => void;
  }

  let { sessionManagerId, onClose }: Props = $props();

  // Opening the drawer asks for the session's current ports. Detections are pushed once, when a
  // listener appears, so a drawer that only ever waited for them showed nothing for a session
  // that joined a connection whose listeners were already known.
  $effect(() => {
    if (sessionManagerId) portForwardStore.refresh(sessionManagerId);
  });

  const forwards = $derived(
    sessionManagerId ? portForwardStore.forwardsForSession(sessionManagerId) : []
  );
  const prompts = $derived(
    sessionManagerId ? portForwardStore.promptsForSession(sessionManagerId) : []
  );
  const activeCount = $derived(
    sessionManagerId ? portForwardStore.activeCountForSession(sessionManagerId) : 0
  );
  const elsewhere = $derived(portForwardStore.promptCountExcept(sessionManagerId));

  function copy(entry: ForwardEntry) {
    if (entry.localPort === undefined) return;
    void navigator.clipboard?.writeText(`localhost:${entry.localPort}`);
  }

  function open(entry: ForwardEntry) {
    const url = portForwardStore.localUrl(entry);
    // Already this machine's address (the forward's local port), so no session manager: it opens
    // as is, in the user's browser rather than a bare WebView window.
    if (url) void openPage({ url });
  }

  function portLabel(entry: ForwardEntry): string {
    return entry.serviceName ?? entry.processName ?? entry.protocol;
  }

  function promptLabel(p: { serviceName?: string; processName?: string }): string {
    return p.serviceName ?? p.processName ?? 'A service';
  }
</script>

<div class="ports" data-testid="ports-panel">
  <div class="header">
    <span class="title">Ports</span>
    <span class="count" class:has-active={activeCount > 0} data-testid="ports-count">
      {activeCount}/{forwards.length}
    </span>
    <button data-panel-close class="x" onclick={onClose} title="Close ports drawer" aria-label="Close ports drawer">×</button>
  </div>

  <div class="body">
    {#if !sessionManagerId}
      <div class="status">Waiting for session…</div>
    {:else}
      {#each prompts as p (p.key)}
        <div class="prompt" data-testid="forward-prompt" data-remote-port={p.remotePort}>
          <div class="prompt-body">
            <span class="prompt-title">{promptLabel(p)} is listening on <b>:{p.remotePort}</b></span>
            <!-- The computer by its name (the forward's own host field is the address it was reached at). -->
            <span class="prompt-sub">{getHostname(p.sessionManagerId) ?? ''}</span>
          </div>
          <div class="prompt-actions">
            <button
              class="mini primary"
              data-testid="forward-accept"
              onclick={() => portForwardStore.startForward(p.sessionManagerId, p.remotePort)}
              title="Forward this port now">Forward</button>
            <button
              class="mini"
              onclick={() => portForwardStore.setPolicy(p.sessionManagerId, p.remotePort, 'always')}
              title="Always forward this port on this connection">Always</button>
            <button
              class="mini ghost"
              onclick={() => portForwardStore.dismissPrompt(p.key)}
              title="Dismiss (ask again next time)">Ignore</button>
            <button
              class="mini ghost"
              onclick={() => portForwardStore.setPolicy(p.sessionManagerId, p.remotePort, 'never')}
              title="Never forward this port on this connection">Never</button>
          </div>
        </div>
      {/each}

      {#each forwards as entry (entry.sessionManagerId + ':' + entry.remotePort)}
        <div class="port-row" class:active={entry.active} data-testid="port-row" data-remote-port={entry.remotePort}>
          <div class="port-info">
            <span class="port-num">
              {#if entry.active && entry.localPort !== undefined}
                localhost:<b>{entry.localPort}</b>
                {#if entry.remapped}<span class="remap">→ remote :{entry.remotePort}</span>{/if}
              {:else}
                :{entry.remotePort}
              {/if}
            </span>
            <span class="port-svc">{portLabel(entry)}{entry.serviceName && entry.processName ? ` · ${entry.processName}` : ''}{entry.policy === 'ask' ? '' : ` · ${entry.policy}`}</span>
          </div>
          <div class="port-actions">
            {#if entry.policy !== 'ask'}
              <!-- A saved answer keeps the prompt away, so the row is the only place to take it back. -->
              <button
                class="mini ghost"
                data-testid="port-ask-again"
                onclick={() => portForwardStore.setPolicy(entry.sessionManagerId, entry.remotePort, 'ask')}
                title={`Forget "${entry.policy}" for this port; you are asked the next time it appears`}>Ask again</button>
            {/if}
            {#if entry.active}
              {#if portForwardStore.isWeb(entry)}
                <button class="mini" onclick={() => open(entry)} title="Open in browser">Open</button>
              {/if}
              <button class="mini" onclick={() => copy(entry)} title="Copy localhost:port">Copy</button>
              <button
                class="mini"
                data-testid="port-stop"
                onclick={() => portForwardStore.stopForward(entry.sessionManagerId, entry.remotePort)}
                title="Stop forwarding">Stop</button>
            {:else}
              <button
                class="mini primary"
                data-testid="port-forward"
                onclick={() => portForwardStore.startForward(entry.sessionManagerId, entry.remotePort)}
                title="Forward this port">Forward</button>
            {/if}
          </div>
        </div>
      {/each}

      {#if prompts.length === 0 && forwards.length === 0}
        <div class="status" data-testid="ports-empty">
          No listening ports detected for this session.
        </div>
      {/if}

      {#if elsewhere > 0}
        <!-- Named rather than merged in: acting on another session's port from here would
             forward a port on a host this desktop is not attached to. -->
        <div class="status elsewhere" data-testid="ports-elsewhere">
          {elsewhere} pending on {elsewhere === 1 ? 'another desktop' : 'other desktops'}
        </div>
      {/if}
    {/if}
  </div>
</div>

<style>
  .ports {
    height: 100%;
    display: flex;
    flex-direction: column;
    overflow: hidden;
    font-family: var(--font-mono);
  }

  .header {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 6px 10px;
    border-bottom: 1px solid var(--border-color);
    color: var(--fg-muted);
    font-size: calc(var(--font-size) * 0.72);
    text-transform: uppercase;
    letter-spacing: 0.5px;
    flex-shrink: 0;
  }

  .title { flex: 1; }

  .count {
    padding: 0 6px;
    border-radius: 999px;
    background: var(--bg-tertiary);
    color: var(--fg-muted);
  }

  .count.has-active {
    background: var(--accent-blue);
    color: var(--bg-primary);
    font-weight: 600;
  }

  .x {
    background: transparent;
    border: none;
    color: var(--fg-muted);
    cursor: pointer;
    font-size: 1.1em;
    line-height: 1;
    padding: 0 2px;
  }

  .x:hover { color: var(--fg-primary); }

  .body {
    flex: 1;
    overflow-y: auto;
    min-height: 0;
  }

  .status {
    padding: 6px 10px;
    color: var(--fg-muted);
    font-size: calc(var(--font-size) * 0.72);
  }

  .elsewhere {
    border-top: 1px solid var(--border-color);
    font-style: italic;
  }

  .prompt {
    padding: 8px 10px;
    border-bottom: 1px solid var(--border-color);
    border-left: 3px solid var(--accent-blue);
    background: var(--bg-secondary);
  }

  .prompt-body {
    display: flex;
    flex-direction: column;
    gap: 2px;
    margin-bottom: 6px;
  }

  .prompt-title {
    color: var(--fg-primary);
    font-size: calc(var(--font-size) * 0.8);
  }

  .prompt-sub {
    color: var(--fg-muted);
    font-size: calc(var(--font-size) * 0.72);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .prompt-actions {
    display: flex;
    gap: 4px;
    flex-wrap: wrap;
  }

  .port-row {
    display: flex;
    justify-content: space-between;
    align-items: center;
    gap: 8px;
    padding: 6px 10px;
    border-bottom: 1px solid var(--border-color);
  }

  .port-info {
    display: flex;
    flex-direction: column;
    gap: 1px;
    min-width: 0;
  }

  .port-num {
    color: var(--fg-primary);
    font-size: calc(var(--font-size) * 0.8);
  }

  .remap {
    color: var(--fg-muted);
    font-size: calc(var(--font-size) * 0.7);
    margin-left: 4px;
  }

  .port-svc {
    color: var(--fg-muted);
    font-size: calc(var(--font-size) * 0.72);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .port-actions {
    display: flex;
    gap: 4px;
    flex-shrink: 0;
  }

  .mini {
    padding: 2px 8px;
    border: 1px solid var(--border-color);
    border-radius: var(--border-radius);
    background: transparent;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.72);
    cursor: pointer;
  }

  .mini:hover { background: var(--bg-hover, var(--bg-tertiary)); }

  .mini.primary {
    background: var(--accent-blue);
    border-color: var(--accent-blue);
    color: var(--bg-primary);
    font-weight: 600;
  }

  .mini.ghost { color: var(--fg-muted); }

  .port-row.active .port-num b { color: var(--accent-green); }
</style>
