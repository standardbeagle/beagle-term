<script lang="ts">
  import { onMount } from 'svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { planView } from '$lib/stores/plan-view.svelte';
  import { sameRemoteEndpoint } from '$lib/utils/psremote-options';

  /**
   * The PowerShell sessions the user has on a computer that nobody is connected to — including
   * ones started outside BeagleTerm (`New-PSSession` + `Disconnect-PSSession`, `Invoke-Command
   * -InDisconnectedSession`) — and a button that opens each as a tab. The listing and the attach
   * URI come from the daemon (`sm.remoteSessions`); this only renders them.
   */
  interface Props {
    /** The profile's `psremote://` URI. */
    uri: string;
    /** The profile's connection key, as the backend names it: its host, user, port, transport and endpoint. */
    connectionKey?: string | null;
    hostLabel: string;
  }

  interface RemoteSession {
    instanceId: string;
    name: string;
    state: string;
    availability: string;
    configurationName?: string;
    computerName?: string;
    /** How long the host keeps it from its disconnect, in words. */
    keptFor?: string | null;
    uri: string;
  }

  interface SessionsPayload {
    host: string;
    sessions: RemoteSession[];
  }

  let { uri, connectionKey, hostLabel }: Props = $props();

  let loading = $state(false);
  let error = $state<string | null>(null);
  let sessions = $state<RemoteSession[] | null>(null);
  const lifetime = new AbortController();

  /** What the host granted an open session of this connection; nothing is known before one is open. */
  const limit = $derived(
    [...sessionManagerStore.sessionManagers.values()].find((m) => m.remoteIdleLimit && m.state !== 'retired'
      && (m.connectionUri === uri || sameRemoteEndpoint(m.connectionKey, connectionKey)))?.remoteIdleLimit
  );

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
    // The settings were opened over a planning page, say: it would hide the session.
    planView.close();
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
          <span class="ps-meta">{s.configurationName ?? ''} · {s.state} · {s.availability}{s.keptFor ? ` · kept ${s.keptFor} from its disconnect` : ''}</span>
          <button type="button" class="action-btn" onclick={() => attach(s)}>Attach</button>
        </li>
      {/each}
    </ul>
  {/if}
  {#if limit}
    <div class="ps-sessions-limit" data-testid="psremote-idle-limit">
      <p>{limit.sentence}</p>
      {#if limit.raise?.command}
        <p>To allow longer, an administrator runs this on {limit.raise.runOn ?? hostLabel}:</p>
        <code>{limit.raise.command}</code>
        {#if limit.raise.opens}<p class="opens">What it does: {limit.raise.opens}.</p>{/if}
        <button type="button" class="action-btn" onclick={() => navigator.clipboard?.writeText(limit.raise!.command!)}>
          Copy command
        </button>
      {:else if limit.raise?.advice}
        <p>{limit.raise.advice}</p>
      {/if}
    </div>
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

  .ps-sessions-limit {
    margin-top: 8px;
  }

  .ps-sessions-limit p {
    margin: 0 0 4px;
  }

  .ps-sessions-limit code {
    display: block;
    margin: 0 0 4px;
    padding: 4px;
    background: var(--surface-raised);
    white-space: pre-wrap;
    overflow-wrap: anywhere;
    user-select: text;
  }

  .ps-sessions-limit .opens {
    color: var(--tx-warn);
  }

  .ps-sessions-empty {
    opacity: 0.7;
    margin-top: 6px;
  }
</style>
