<script lang="ts">
  import { onMount } from 'svelte';
  import { tryRequest } from '$lib/stores/rpc';

  /**
   * The PowerShell sessions the user has on a computer that nobody is connected to — including
   * ones started outside BeagleTerm (`New-PSSession` + `Disconnect-PSSession`, `Invoke-Command
   * -InDisconnectedSession`) — and a button that opens each as a tab. The listing and the attach
   * URI come from the daemon (`sm.remoteSessions`); this only renders them.
   */
  interface Props {
    /** The profile's `psremote://` URI. */
    uri: string;
    hostLabel: string;
  }

  interface RemoteSession {
    instanceId: string;
    name: string;
    state: string;
    availability: string;
    configurationName?: string;
    computerName?: string;
    uri: string;
  }

  interface SessionsPayload {
    host: string;
    sessions: RemoteSession[];
  }

  let { uri, hostLabel }: Props = $props();

  let loading = $state(false);
  let error = $state<string | null>(null);
  let sessions = $state<RemoteSession[] | null>(null);
  const lifetime = new AbortController();

  async function refresh() {
    loading = true;
    error = null;
    try {
      const outcome = await tryRequest<SessionsPayload>('psremote:list-sessions', { uri }, {
        resultTypes: ['psremote:sessions'],
        errorTypes: ['psremote:error'],
        signal: lifetime.signal,
        timeoutMs: 60_000
      });
      if (!outcome.ok) {
        if (outcome.error.code !== 'aborted') error = outcome.error.message;
        return;
      }
      sessions = outcome.value.sessions ?? [];
    } finally {
      loading = false;
    }
  }

  async function attach(s: RemoteSession) {
    // Loaded on use: the editor is a settings dialog and must not drag the desktop store (and
    // everything it imports) into its own module graph.
    const { desktopStore } = await import('$lib/stores/desktop.svelte');
    const desktopId = desktopStore.activeDesktopId;
    if (!desktopId) return;
    desktopStore.createAndConnectProcess(desktopId, 'psremote', s.uri, `${s.name} (${hostLabel})`, { byUser: true });
  }

  onMount(() => () => lifetime.abort());
</script>

<div class="ps-sessions" data-testid="psremote-sessions">
  <div class="ps-sessions-head">
    <span>Disconnected sessions on {hostLabel}</span>
    <button type="button" class="action-btn" onclick={refresh} disabled={loading}>
      {loading ? 'Listing...' : sessions ? 'Refresh' : 'List'}
    </button>
  </div>
  {#if error}
    <div class="ps-sessions-error" role="alert">{error}</div>
  {:else if sessions && sessions.length === 0}
    <div class="ps-sessions-empty">None — every session you have there is connected, or there are none.</div>
  {:else if sessions}
    <ul>
      {#each sessions as s (s.instanceId)}
        <li>
          <span class="ps-name" title={s.instanceId}>{s.name}</span>
          <span class="ps-meta">{s.configurationName ?? ''} · {s.state} · {s.availability}</span>
          <button type="button" class="action-btn" onclick={() => attach(s)}>Attach</button>
        </li>
      {/each}
    </ul>
  {/if}
</div>

<style>
  .ps-sessions {
    margin-top: 12px;
    border-top: 1px solid var(--border);
    padding-top: 8px;
    font-size: calc(12 * var(--px));
  }

  .ps-sessions-head {
    display: flex;
    justify-content: space-between;
    align-items: center;
    gap: 8px;
  }

  ul {
    list-style: none;
    margin: 6px 0 0;
    padding: 0;
  }

  li {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 3px 0;
  }

  .ps-name {
    font-weight: 600;
  }

  .ps-meta {
    flex: 1;
    opacity: 0.7;
  }

  .ps-sessions-error {
    color: var(--intent-error);
    margin-top: 6px;
  }

  .action-btn {
    padding: 2px 10px;
    border: 1px solid var(--border);
    border-radius: 3px;
    background: var(--surface-raised);
    color: var(--text-primary);
    cursor: pointer;
    font-size: calc(12 * var(--px));
  }

  .action-btn:disabled {
    opacity: 0.6;
    cursor: default;
  }

  .ps-sessions-empty {
    opacity: 0.7;
    margin-top: 6px;
  }
</style>
