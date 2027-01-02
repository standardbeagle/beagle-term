<script lang="ts">
  /** The line over the terminal while its host is not connected: what the connect is doing, its acts and its diagnostics. */
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { remoteConnectionKey, connectionStore, formatFailureReason } from '$lib/stores/connection.svelte';
  import { uploadPercent } from '$lib/utils/connection-stages';
  import { hostLabelOf, hostPhrases, hostReconnect } from '$lib/utils/connection-summary';
  import ConnectionMark from '../ConnectionMark.svelte';
  import ConnectionProgressDetail from '$lib/components/ConnectionProgressDetail.svelte';

  interface Props {
    /** The last diagnostics of each connection, by connection key. */
    doctorResults: Map<string, { stage: string; status: string; message: string; fix?: string; fixAction?: string }[]>;
    doctorExpanded: Map<string, boolean>;
  }

  let { doctorResults, doctorExpanded = $bindable() }: Props = $props();

  const activeSessionManagerId = $derived(desktopStore.activeForegroundProcess?.sessionManagerId);

  // Derive connectionKey for the active foreground process
  const activeConnectionKey = $derived.by(() => {
    const proc = desktopStore.activeForegroundProcess;
    return remoteConnectionKey(proc?.sessionManagerId);
  });

  // Connection state for the active foreground process
  const foregroundProcess = $derived(desktopStore.activeForegroundProcess);
  const activeSmState = $derived(
    foregroundProcess ? sessionManagerStore.getStateForProcess(foregroundProcess) : undefined
  );
  const showReconnectBanner = $derived(
    activeSmState === 'disconnected' ||
    activeSmState === 'failed' ||
    activeSmState === 'reconnecting'
  );

  // Stage progress from connection store — used to show upload progress in reconnect banner
  const activeConnectionState = $derived(
    activeConnectionKey ? connectionStore.getConnectionState(activeConnectionKey) : undefined
  );
  /** Long absent and probed quietly: said once, calmly, with nothing turning. */
  const hostAway = $derived(activeSmState === 'reconnecting' && activeConnectionState?.away === true);
  const activeStageMessage = $derived(
    activeConnectionState?.stageMessage ?? null
  );
  // Shared with the connection picker so the two cannot disagree about what upload progress is.
  const uploadPct = $derived(
    uploadPercent(activeConnectionState?.stage, activeStageMessage)
  );
  const isUploadStage = $derived(uploadPct !== null);

  // The banner and the rail press the same reconnect (connection-summary): one in flight per host,
  // shown here and on the rail alike, and pending until the session is usable — not until the
  // backend says it started. The banner's own manager goes first.
  const hostActs = hostReconnect();
  const reconnectInFlight = $derived(!!activeConnectionKey && hostActs.isReconnecting(activeConnectionKey));
  const reconnectRefusal = $derived.by(() => {
    const v = activeConnectionKey ? hostActs.view(activeConnectionKey) : undefined;
    return v?.phase === 'refused' ? v.message : null;
  });

  function reconnectFromBanner() {
    const smId = activeSessionManagerId;
    if (!smId) return;
    if (activeConnectionKey) void hostActs.reconnectHost(activeConnectionKey, smId);
    else void sessionManagerStore.reconnect(smId);
  }

  function cancelFromBanner() {
    const smId = activeSessionManagerId;
    if (!smId) return;
    if (activeConnectionKey) hostActs.cancelHost(activeConnectionKey, smId);
    else sessionManagerStore.cancelReconnect(smId);
  }
</script>

<!-- A host on an older session server is asked about once, app-wide, by the header line
     (ReplaceServersBar) — not here, where it showed only on the open tab, once per host. -->
{#if showReconnectBanner && activeSessionManagerId}
  <div
    class="reconnect-banner"
    class:reconnecting={activeSmState === 'reconnecting'}
    class:away={hostAway}
    class:failed={activeSmState === 'failed'}
    class:disconnected={activeSmState === 'disconnected'}
  >
    <span class="reconnect-icon">
      {#if hostAway}
        <ConnectionMark kind="reconnecting" />
      {:else if activeSmState === 'reconnecting'}
        <span class="spinner"></span>
      {:else}
        !
      {/if}
    </span>
    <span class="reconnect-message">
      {#if hostAway && activeConnectionState}
        {hostPhrases(hostLabelOf(activeConnectionKey!, sessionManagerStore.getSessionManager(activeSessionManagerId)?.hostLabel), activeConnectionState).join(' · ')}
      {:else if activeSmState === 'reconnecting'}
        {#if activeStageMessage}
          {activeStageMessage}
        {:else}
          Reconnecting...
        {/if}
      {:else if activeSmState === 'failed'}
        {activeConnectionState ? formatFailureReason(activeConnectionState) : 'Connection failed'}
      {:else}
        Connection lost
      {/if}
      {#if reconnectRefusal}
        <span class="reconnect-refusal">· {reconnectRefusal}</span>
      {/if}
    </span>
    {#if isUploadStage && uploadPct !== null}
      <span class="upload-progress-bar">
        <span class="upload-progress-fill" style="width: {uploadPct}%"></span>
      </span>
    {/if}
    <div class="reconnect-actions">
      {#if hostAway && !reconnectInFlight}
        <button type="button" class="reconnect-btn primary" onclick={reconnectFromBanner}>
          Reconnect now
        </button>
      {/if}
      {#if activeSmState === 'reconnecting' || reconnectInFlight}
        {#if reconnectInFlight && activeSmState !== 'reconnecting'}
          <button type="button" class="reconnect-btn primary" disabled>Reconnecting…</button>
        {/if}
        <button type="button" class="reconnect-btn cancel" onclick={cancelFromBanner}>
          {hostAway && !reconnectInFlight ? 'Stop trying' : 'Cancel'}
        </button>
      {:else}
        <button type="button" class="reconnect-btn primary" onclick={reconnectFromBanner}>
          Reconnect
        </button>
      {/if}
    </div>
  </div>
  <!-- The banner's one line says what the connect is doing NOW; the trail says what it has
       already done and how long each step took. On a failure it is the last thing that
       worked, which is where diagnosis starts. -->
  {#if activeConnectionState?.stages?.length && !hostAway}
    <div class="reconnect-progress">
      <ConnectionProgressDetail
        stages={activeConnectionState.stages}
        live={activeSmState === 'reconnecting'}
        limit={5}
      />
    </div>
  {/if}
  {#if activeSmState === 'failed' && activeConnectionKey && doctorResults.has(activeConnectionKey)}
    {@const results = doctorResults.get(activeConnectionKey)!}
    {@const expanded = doctorExpanded.get(activeConnectionKey) ?? false}
    <div class="doctor-section">
      <button
        type="button"
        class="doctor-toggle"
        onclick={() => {
          const next = new Map(doctorExpanded);
          next.set(activeConnectionKey, !expanded);
          doctorExpanded = next;
        }}
      >
        <span class="doctor-toggle-icon">{expanded ? '▼' : '►'}</span>
        Diagnostics
      </button>
      {#if expanded}
        <ul class="doctor-results">
          {#each results as result (result.stage)}
            <li class="doctor-result doctor-result--{result.status}">
              <span class="doctor-stage">{result.stage}</span>
              <span class="doctor-message">{result.message}</span>
              {#if result.fix}
                <span class="doctor-fix">{result.fix}</span>
              {/if}
            </li>
          {/each}
        </ul>
      {/if}
    </div>
  {/if}
{/if}

<style>
  /* Reconnect banner */
  .reconnect-banner {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm, 8px);
    padding: var(--spacing-xs, 4px) var(--spacing-md, 12px);
    flex-shrink: 0;
    font-size: 0.85em;
    border-bottom: 1px solid var(--border-color);
  }

  .reconnect-banner.disconnected,
  .reconnect-banner.failed {
    background-color: color-mix(in srgb, var(--intent-error) 12%, var(--bg-primary));
    color: var(--intent-error);
  }

  .reconnect-banner.reconnecting {
    background-color: color-mix(in srgb, var(--intent-warning) 12%, var(--bg-primary));
    color: var(--intent-warning);
  }

  /* A state that can last all night: stated, not alarmed. */
  .reconnect-banner.away {
    background-color: var(--bg-secondary);
    color: var(--text-muted);
  }

  .reconnect-icon {
    font-weight: bold;
    font-size: 1.1em;
    flex-shrink: 0;
    width: 16px;
    height: 16px;
    display: flex;
    align-items: center;
    justify-content: center;
  }

  .reconnect-message {
    flex: 1;
  }

  .upload-progress-bar {
    flex-shrink: 0;
    width: 80px;
    height: 6px;
    border-radius: 3px;
    background-color: color-mix(in srgb, currentColor 20%, transparent);
    overflow: hidden;
    display: inline-block;
    vertical-align: middle;
  }

  .upload-progress-fill {
    display: block;
    height: 100%;
    background-color: currentColor;
    border-radius: 3px;
    transition: width 0.3s ease;
  }

  .reconnect-actions {
    display: flex;
    gap: var(--spacing-xs, 4px);
    flex-shrink: 0;
  }

  .reconnect-btn {
    padding: 3px 12px;
    border: none;
    border-radius: 4px;
    font-size: 0.85em;
    font-weight: 500;
    cursor: pointer;
    transition: all 0.15s;
  }

  .reconnect-btn.primary {
    background-color: var(--accent);
    color: var(--text-on-accent);
  }

  .reconnect-btn.primary:hover {
    background-color: color-mix(in srgb, var(--accent) 85%, white);
  }

  .reconnect-btn:disabled {
    opacity: 0.6;
    cursor: default;
  }

  .reconnect-refusal {
    margin-left: 4px;
    opacity: 0.85;
  }

  .reconnect-btn.cancel {
    background-color: var(--bg-tertiary);
    color: var(--fg-secondary);
  }

  .reconnect-btn.cancel:hover {
    background-color: var(--bg-secondary);
  }

  .spinner {
    display: inline-block;
    width: 12px;
    height: 12px;
    border: 2px solid currentColor;
    border-top-color: transparent;
    border-radius: 50%;
    animation: spin 0.8s linear infinite;
  }

  @keyframes spin {
    to { transform: rotate(360deg); }
  }

  .reconnect-progress {
    flex-shrink: 0;
    padding: 4px 12px 6px;
    border-bottom: 1px solid var(--border-color);
    background-color: var(--bg-secondary);
  }

  .doctor-section {
    flex-shrink: 0;
    border-top: 1px solid var(--border-color);
    background-color: color-mix(in srgb, var(--intent-error) 8%, var(--bg-primary));
    font-size: 0.8em;
  }

  .doctor-toggle {
    display: flex;
    align-items: center;
    gap: 6px;
    width: 100%;
    padding: 4px var(--spacing-md, 12px);
    background: none;
    border: none;
    cursor: pointer;
    color: var(--fg-secondary);
    font-size: inherit;
    text-align: left;
  }

  .doctor-toggle:hover {
    background-color: color-mix(in srgb, var(--intent-error) 12%, var(--bg-primary));
  }

  .doctor-toggle-icon {
    font-size: 0.75em;
    flex-shrink: 0;
  }

  .doctor-results {
    list-style: none;
    margin: 0;
    padding: 0 var(--spacing-md, 12px) var(--spacing-xs, 4px);
  }

  .doctor-result {
    display: grid;
    grid-template-columns: 80px 1fr;
    gap: 4px 8px;
    padding: 2px 0;
    align-items: baseline;
  }

  .doctor-result--error .doctor-stage {
    color: var(--intent-error);
  }

  .doctor-result--warning .doctor-stage {
    color: var(--intent-warning);
  }

  .doctor-result--ok .doctor-stage {
    color: var(--intent-success);
  }

  .doctor-stage {
    font-weight: 600;
    font-size: 0.9em;
    font-family: monospace;
  }

  .doctor-message {
    color: var(--fg-primary);
  }

  .doctor-fix {
    grid-column: 2;
    color: var(--fg-secondary);
    font-style: italic;
  }
</style>
