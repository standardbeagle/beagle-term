<script lang="ts">
  import { hostLabelOf } from '$lib/utils/host-name';
  import { onMount, flushSync } from 'svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { remoteConnectionKey } from '$lib/stores/connection.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { send, on } from '$lib/stores/messages';
  import { startPendingAttempt } from '$lib/stores/agent-attempt';
  import { tryRequest } from '$lib/stores/rpc';

  /**
   * Silence budget for listing a host's sessions; the backend's heartbeat restarts it. The list
   * was a bare send whose only end was its reply, so a host that stopped answering left
   * "Fetching sessions..." spinning for as long as the dialog stayed open.
   */
  const LIST_SILENCE_MS = 30_000;
  /** Silence budget for an attach; the backend's `rpc:progress` heartbeat restarts it. */
  const ATTACH_SILENCE_MS = 30_000;

  interface Props {
    onClose: () => void;
  }

  let { onClose }: Props = $props();

  interface RemoteSession {
    sessionId: string;
    type: string;
    name: string;
    cwd: string;
    createdAt?: string;
  }

  type Step = 'select-connection' | 'select-session';

  let step = $state<Step>('select-connection');
  let selectedSessionManagerId = $state<string | null>(null);
  /**
   * The selected connection's key, as the BACKEND computed it (`remoteConnectionKey`). Never the
   * URI with its scheme stripped: the backend fills in what the URI leaves out (`workspace://host`
   * is keyed `user@host:22`), so a stripped URI named no connection and every list and attach
   * answered "Not connected".
   */
  let selectedConnectionKey = $state<string | null>(null);
  let sessions = $state<RemoteSession[]>([]);
  let loading = $state(false);
  let error = $state<string | null>(null);

  // Connected remote session managers, keyed and labelled by what the backend reported for them.
  const connectedRemotes = $derived(() => {
    const results: { id: string; label: string; connectionKey: string }[] = [];
    const seen = new Set<string>();
    for (const [id, sm] of sessionManagerStore.sessionManagers) {
      if (sm.state !== 'connected' || sm.connectionKind === 'local') continue;
      const key = remoteConnectionKey(id);
      // One entry per connection: several tabs on a host each hold a manager on the same link.
      if (!key || seen.has(key)) continue;
      seen.add(key);
      results.push({ id, label: hostLabelOf(key, sm.hostLabel), connectionKey: key });
    }
    return results;
  });

  function handleKeyDown(event: KeyboardEvent) {
    if (event.key === 'Escape') {
      if (step === 'select-session') {
        step = 'select-connection';
        selectedSessionManagerId = null;
        selectedConnectionKey = null;
        sessions = [];
        error = null;
        resetAttach();
      } else {
        onClose();
      }
    }
  }

  function handleBackdropClick(event: MouseEvent) {
    if ((event.target as HTMLElement).classList.contains('overlay')) {
      onClose();
    }
  }

  let selectedRemote: { id: string; connectionKey: string } | null = null;
  let disposeListWait: (() => void) | null = null;

  function settleListWait() {
    disposeListWait?.();
    disposeListWait = null;
  }

  function selectConnection(remote: { id: string; connectionKey: string }) {
    selectedRemote = remote;
    selectedSessionManagerId = remote.id;
    selectedConnectionKey = remote.connectionKey;
    step = 'select-session';
    loading = true;
    error = null;
    sessions = [];

    settleListWait();
    const correlationId = crypto.randomUUID();
    disposeListWait = startPendingAttempt({
      correlationId,
      timeoutMs: LIST_SILENCE_MS,
      onSilence: () => {
        settleListWait();
        if (!loading) return;
        loading = false;
        error = 'The host did not answer with its session list.';
        flushSync();
      }
    });
    send('connection:listSessions', { connectionKey: remote.connectionKey, correlationId });
  }

  function retryList() {
    if (selectedRemote) selectConnection(selectedRemote);
  }

  /**
   * The session being attached, and why it failed. The dialog stays open until the attach is
   * answered: it used to close on send, and a failed attach (`connection:attach:error`) had no
   * listener at all — the user picked a session and nothing happened, with no way to know why.
   */
  let attaching = $state<RemoteSession | null>(null);
  let attachError = $state<string | null>(null);
  /**
   * The live client that holds the session this attach was refused for (`held-elsewhere`). The
   * shell is alive in another window: the dialog says so and offers to take it over, naming that
   * holder — the daemon refuses an unnamed takeover, so a stale offer cannot displace a holder that
   * has changed since.
   */
  let attachHolder = $state<string | null>(null);
  let attachFailedFor: RemoteSession | null = null;
  let attachAbort: AbortController | null = null;

  async function selectSession(session: RemoteSession, takeover?: string) {
    const connectionKey = selectedConnectionKey;
    if (!connectionKey || attaching) return;
    const desktopId = desktopStore.activeDesktopId;
    if (!desktopId) return;

    attaching = session;
    attachError = null;
    attachHolder = null;
    attachFailedFor = null;
    attachAbort?.abort();
    const abort = (attachAbort = new AbortController());

    // A PS session is answered with `session:created`, a PTY with `pty:created`; both carry the
    // request's correlation id (ConnectionHandler replies via ReplyAs).
    const outcome = await tryRequest('connection:attach', {
      connectionKey,
      sessionId: session.sessionId,
      desktopId,
      sessionType: session.type,
      ...(takeover ? { takeover } : {})
    }, {
      resultTypes: ['session:created', 'pty:created'],
      errorTypes: ['connection:attach:error'],
      timeoutMs: ATTACH_SILENCE_MS,
      signal: abort.signal
    });
    if (abort.signal.aborted) return;
    attachAbort = null;

    if (outcome.ok) {
      // A PowerShell session becomes a tab HERE, in the window that asked. The reply is a
      // broadcast every window receives; adopting it from the bus opened the tab in all of them.
      const created = outcome.value as { type?: string } & Parameters<typeof desktopStore.adoptAttachedSession>[0];
      if (created?.type === 'ps') {
        // Null: the reply could not name the session to reconnect to (no key, no connected
        // manager for the host). Opening a tab anyway would connect a fresh shell under the
        // attached one's name — say so instead.
        if (desktopStore.adoptAttachedSession(created) === null) {
          attaching = null;
          attachFailedFor = session;
          attachError = 'The host did not identify the session to attach.';
          flushSync();
          return;
        }
      }
      // A PTY's reply (`pty:created`) likewise: adopted here, never from the bus.
      else desktopStore.adoptAttachedPty(outcome.value as Parameters<typeof desktopStore.adoptAttachedPty>[0]);
      attaching = null;
      onClose();
      return;
    }
    attaching = null;
    attachFailedFor = session;
    const refusal = outcome.error.payload as { code?: string; holderClientId?: string } | undefined;
    attachHolder = refusal?.code === 'held-elsewhere' && refusal.holderClientId ? refusal.holderClientId : null;
    attachError = outcome.error.code === 'timeout'
      ? 'The host did not answer the attach.'
      : attachHolder
        ? 'Another window is using this session.'
        : outcome.error.message;
    flushSync();
  }

  function resetAttach() {
    attachAbort?.abort();
    attachAbort = null;
    attaching = null;
    attachError = null;
    attachHolder = null;
    attachFailedFor = null;
  }

  function retryAttach() {
    const session = attachFailedFor;
    if (session) void selectSession(session);
  }

  function takeOverAttach() {
    const session = attachFailedFor;
    const holder = attachHolder;
    if (session && holder) void selectSession(session, holder);
  }

  function formatTime(iso?: string): string {
    if (!iso) return '--';
    try {
      const date = new Date(iso);
      return date.toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit' });
    } catch {
      return iso;
    }
  }

  onMount(() => {
    // Replies name their connection by key; one for a connection this dialog did not ask about
    // (or no key at all — a blank never matches a blank) is not ours. Bus callbacks: each write is
    // flushed so the list paints now (flush-sync rule).
    const unsubSessions = on<{ connectionKey: string; sessions: RemoteSession[] }>(
      'connection:sessions',
      (payload) => {
        if (!selectedConnectionKey || payload.connectionKey !== selectedConnectionKey) return;
        settleListWait();
        sessions = payload.sessions;
        loading = false;
        flushSync();
      }
    );

    const unsubError = on<{ connectionKey: string; error: string }>(
      'connection:sessions:error',
      (payload) => {
        if (!selectedConnectionKey || payload.connectionKey !== selectedConnectionKey) return;
        settleListWait();
        error = payload.error;
        loading = false;
        flushSync();
      }
    );

    return () => {
      settleListWait();
      attachAbort?.abort();
      unsubSessions();
      unsubError();
    };
  });
</script>

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="overlay" onkeydown={handleKeyDown} onclick={handleBackdropClick} role="dialog" aria-label="Attach remote session" tabindex="-1">
  <div class="dialog-card">
    <div class="dialog-header">
      <h2>
        {#if step === 'select-connection'}
          Attach Remote Session
        {:else}
          {@const sm = selectedSessionManagerId ? sessionManagerStore.getSessionManager(selectedSessionManagerId) : undefined}
          Sessions on {selectedConnectionKey ? hostLabelOf(selectedConnectionKey, sm?.hostLabel) : (sm?.hostLabel ?? selectedSessionManagerId)}
        {/if}
      </h2>
      {#if step === 'select-session'}
        <button type="button" class="back-btn" onclick={() => {
          step = 'select-connection';
          selectedSessionManagerId = null;
          selectedConnectionKey = null;
          sessions = [];
          error = null;
          resetAttach();
        }}>Back</button>
      {/if}
    </div>

    {#if step === 'select-connection'}
      {#if connectedRemotes().length === 0}
        <p class="empty-state">No active remote connections.</p>
      {:else}
        <ul class="item-list" role="listbox">
          {#each connectedRemotes() as remote}
            <li>
              <button
                type="button"
                class="item-btn"
                onclick={() => selectConnection(remote)}
                role="option"
                aria-selected="false"
              >
                <span class="item-icon connection-icon">S</span>
                <span class="item-label">{remote.label}</span>
              </button>
            </li>
          {/each}
        </ul>
      {/if}
    {:else if step === 'select-session'}
      {#if attaching}
        <div class="loading-state" data-testid="attach-pending">
          <span class="spinner"></span>
          <span>Attaching to {attaching.name || attaching.sessionId.slice(0, 8)}...</span>
        </div>
      {:else if attachError}
        <div class="error-state" role="alert" data-testid="attach-error">
          <span class="error-icon">!</span>
          <span>{attachError}</span>
          {#if attachHolder}
            <button type="button" class="back-btn" data-testid="attach-takeover" onclick={takeOverAttach}>Take over</button>
          {/if}
          <button type="button" class="back-btn" data-testid="attach-retry" onclick={retryAttach}>Retry</button>
        </div>
      {/if}
      {#if loading}
        <div class="loading-state">
          <span class="spinner"></span>
          <span>Fetching sessions...</span>
        </div>
      {:else if error}
        <div class="error-state">
          <span class="error-icon">!</span>
          <span>{error}</span>
          <button type="button" class="back-btn" data-testid="attach-list-retry" onclick={retryList}>Retry</button>
        </div>
      {:else if sessions.length === 0}
        <p class="empty-state">No sessions available on this host.</p>
      {:else}
        <ul class="item-list" role="listbox">
          {#each sessions as session}
            <li>
              <button
                type="button"
                class="item-btn"
                disabled={attaching !== null}
                onclick={() => selectSession(session)}
                role="option"
                aria-selected="false"
              >
                <span class="item-icon" class:type-pty={session.type === 'pty'} class:type-ps={session.type === 'ps'}>
                  {session.type === 'pty' ? 'T' : 'P'}
                </span>
                <div class="session-info">
                  <span class="session-name">{session.name || session.sessionId.slice(0, 8)}</span>
                  <span class="session-meta">
                    <span class="session-type">{session.type === 'pty' ? 'PTY' : 'PowerShell'}</span>
                    {#if session.cwd}
                      <span class="session-cwd">{session.cwd}</span>
                    {/if}
                    <span class="session-time">{formatTime(session.createdAt)}</span>
                  </span>
                </div>
              </button>
            </li>
          {/each}
        </ul>
      {/if}
    {/if}

    <div class="actions">
      <button type="button" class="cancel-btn" onclick={onClose}>Cancel</button>
    </div>
  </div>
</div>

<style>
  .overlay {
    position: fixed;
    inset: 0;
    z-index: 2000;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }

  .dialog-card {
    background-color: var(--surface-raised);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 20px 24px;
    max-width: 480px;
    width: 90%;
    max-height: 70vh;
    display: flex;
    flex-direction: column;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }

  .dialog-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    margin-bottom: 12px;
  }

  h2 {
    margin: 0;
    font-size: 1.05em;
    font-weight: 600;
    color: var(--text-primary);
  }

  .back-btn {
    padding: 4px 10px;
    border-radius: 4px;
    font-size: 0.8em;
    cursor: pointer;
    border: 1px solid var(--border);
    background: transparent;
    color: var(--text-primary);
  }

  .back-btn:hover {
    background-color: var(--surface-hover);
  }

  .item-list {
    list-style: none;
    margin: 0;
    padding: 0;
    overflow-y: auto;
    flex: 1;
    min-height: 0;
  }

  .item-btn {
    display: flex;
    align-items: center;
    gap: 10px;
    width: 100%;
    padding: 8px 12px;
    background: transparent;
    border: none;
    border-radius: 4px;
    color: var(--text-primary);
    font-family: var(--font-mono, monospace);
    font-size: 0.9em;
    cursor: pointer;
    text-align: left;
  }

  .item-btn:hover {
    background-color: var(--surface-hover);
  }

  .item-icon {
    display: flex;
    align-items: center;
    justify-content: center;
    width: 24px;
    height: 24px;
    border-radius: 4px;
    font-size: 0.75em;
    font-weight: 700;
    flex-shrink: 0;
    background-color: color-mix(in srgb, var(--obj-file) 20%, var(--surface-overlay));
    color: var(--obj-file);
  }

  .item-icon.type-pty {
    background-color: color-mix(in srgb, var(--accent-cyan) 20%, var(--surface-overlay));
    color: var(--accent-cyan);
  }

  .item-icon.type-ps {
    background-color: color-mix(in srgb, var(--accent) 20%, var(--surface-overlay));
    color: var(--accent);
  }

  .session-info {
    display: flex;
    flex-direction: column;
    gap: 2px;
    min-width: 0;
  }

  .session-name {
    font-weight: 500;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .session-meta {
    display: flex;
    gap: 8px;
    font-size: 0.8em;
    color: var(--text-muted);
  }

  .session-type {
    font-weight: 600;
    text-transform: uppercase;
    letter-spacing: 0.04em;
  }

  .session-cwd {
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    max-width: 200px;
  }

  .empty-state {
    padding: 24px 12px;
    text-align: center;
    color: var(--text-muted);
    font-size: 0.9em;
  }

  .loading-state {
    display: flex;
    align-items: center;
    justify-content: center;
    gap: 10px;
    padding: 24px 12px;
    color: var(--text-primary);
    font-size: 0.9em;
  }

  .error-state {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 12px;
    border-radius: 4px;
    background-color: color-mix(in srgb, var(--intent-error) 12%, var(--surface-base));
    color: var(--intent-error);
    font-size: 0.9em;
  }

  .error-icon {
    font-weight: bold;
    font-size: 1.1em;
    flex-shrink: 0;
  }

  .spinner {
    display: inline-block;
    width: 14px;
    height: 14px;
    border: 2px solid currentColor;
    border-top-color: transparent;
    border-radius: 50%;
    animation: spin 0.8s linear infinite;
  }

  @keyframes spin {
    to { transform: rotate(360deg); }
  }

  .actions {
    display: flex;
    justify-content: flex-end;
    margin-top: 12px;
  }

  .cancel-btn {
    padding: 6px 16px;
    border-radius: 4px;
    font-size: 0.9em;
    cursor: pointer;
    border: 1px solid var(--border);
    background-color: transparent;
    color: var(--text-primary);
  }

  .cancel-btn:hover {
    background-color: var(--surface-hover);
  }
</style>
