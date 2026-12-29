<script lang="ts">
  import When from '$lib/components/When.svelte';
  import { awayPhrases } from '$lib/utils/connection-summary';
  import { onMount } from 'svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import { connectionKindFromString } from '$lib/utils/connection';
  import { filterConnections, type ConnectionEntry } from '$lib/utils/connection-autocomplete';
  import {
    defaultUserNote,
    draftFromResolution,
    isConnectable,
    resolutionSource,
    resolutionTarget,
    tabName,
    type HostResolution
  } from '$lib/utils/host-box';
  import { sessionStore } from '$lib/stores/session.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import {
    connectionStore,
    formatFailureReason,
    type ConnectionState
  } from '$lib/stores/connection.svelte';
  import type { ConnectionProfile, ConnectionHistoryEntry } from '$lib/types';
  import ConnectionProgressDetail from '$lib/components/ConnectionProgressDetail.svelte';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import { activeConsoleCli, addToActiveConsole } from '$lib/stores/console-add';
  import { consoleStore, type OtherMachine } from '$lib/stores/console.svelte';

  interface Props {
    anchorRect: DOMRect;
    collapsed: boolean;
    onClose: () => void;
    /** Opens Manage Connections, with a new profile filled in from `draft` when given (Save…). */
    onManageConnections?: (draft?: Partial<ConnectionProfile>) => void;
    /**
     * Opens the connection test (Connection Doctor) on a URI: the Host box's Test, and what a
     * typed host's failed connect opens by itself, so it says which step broke and what to do.
     */
    onDiagnose?: (uri: string) => void;
  }

  let { anchorRect, collapsed, onClose, onManageConnections, onDiagnose }: Props = $props();

  /**
   * The Host box. One field for everything someone may know a host by — a name, an address,
   * `user@host`, `host:port`, a pasted `ssh …` line or a URI — that also filters the saved
   * profiles below it. The backend reads it (`connections:resolve`) as it is typed and the box
   * shows the answer: who it logs in as, on which port, through which ~/.ssh/config Host.
   */
  let filter = $state('');
  let hostEl = $state<HTMLInputElement>();
  /** The latest answer; shown only while it answers the text now in the box. */
  let resolution = $state<HostResolution | null>(null);
  /** Hosts to suggest: ~/.ssh/config, known_hosts and WSL, from `connections:list`. */
  let hosts = $state<(ConnectionEntry & { source?: string })[]>([]);
  let resolveAbort: AbortController | null = null;
  let resolveTimer: ReturnType<typeof setTimeout> | null = null;
  let listAbort: AbortController | null = null;
  const RESOLVE_DEBOUNCE_MS = 120;

  const typed = $derived(filter.trim());
  const current = $derived(resolution && resolution.input === typed ? resolution : null);
  const currentDraft = $derived(current ? draftFromResolution(current) : null);

  async function resolveNow(text: string): Promise<HostResolution | null> {
    resolveAbort?.abort();
    const abort = (resolveAbort = new AbortController());
    const outcome = await tryRequest<HostResolution>('connections:resolve', { input: text }, {
      signal: abort.signal,
      // `error` is the answer here (why the text cannot be connected to), not a failed request.
      errorField: false
    });
    if (abort.signal.aborted) return null;
    resolveAbort = null;
    if (!outcome.ok) return null;
    const answer = { ...outcome.value, input: text };
    resolution = answer;
    return answer;
  }

  $effect(() => {
    const text = typed;
    if (resolveTimer !== null) clearTimeout(resolveTimer);
    resolveTimer = null;
    if (!text) {
      resolveAbort?.abort();
      resolution = null;
      return;
    }
    resolveTimer = setTimeout(() => { resolveTimer = null; void resolveNow(text); }, RESOLVE_DEBOUNCE_MS);
  });

  async function loadHosts() {
    listAbort?.abort();
    const abort = (listAbort = new AbortController());
    const outcome = await tryRequest<{ connections: (ConnectionEntry & { source?: string })[] }>(
      'connections:list', {}, { signal: abort.signal });
    if (abort.signal.aborted || !outcome.ok) return;
    listAbort = null;
    const seen = new Set<string>();
    hosts = (outcome.value.connections ?? []).filter((c) => {
      if (c.kind !== 'workspace' && c.kind !== 'wsl') return false;
      const key = c.uri ?? `${c.kind}:${c.name}`;
      return seen.size !== seen.add(key).size;
    });
  }

  onMount(() => {
    hostEl?.focus();
    void loadHosts();
    return () => {
      resolveAbort?.abort();
      listAbort?.abort();
      if (resolveTimer !== null) clearTimeout(resolveTimer);
    };
  });

  /** Saved profiles already name these, so they are not suggested twice. */
  const profileHostnames = $derived(new Set(
    sessionStore.profiles.flatMap((p) => [p.hostname, p.distro].filter((v): v is string => !!v).map((v) => v.toLowerCase()))
  ));

  const suggestions = $derived(
    filterConnections(hosts, typed)
      .filter((h) => !profileHostnames.has(h.name.toLowerCase()))
      .slice(0, typed ? 8 : 6)
  );

  function sourceLabel(h: ConnectionEntry & { source?: string }): string {
    if (h.kind === 'wsl') return 'WSL';
    return h.source === 'known_hosts' ? 'known host' : 'ssh config';
  }

  /**
   * Adds a machine to the CURRENT desktop's console and targets it (docs/features/cli.md, Decision 7): the picker
   * no longer opens a desktop per host. The machine connects in the background; its connecting, failed and
   * cancelled states are on the console's target button and in the target dialog's row (with Cancel and Retry).
   * False when the console cannot take it (an older daemon, a host kind with no session server): the caller then
   * keeps the old path, a desktop with a connected tab.
   */
  function addToConsole(other: OtherMachine, hooks: { onFailed?: () => void; onConnected?: () => void } = {}): boolean {
    const added = addToActiveConsole(other, hooks);
    if (!added) return false;
    void added.then((r) => {
      if ('message' in r) {
        notificationStore.showToast('Could not add the machine', `${other.label}: ${r.message}`, 'error',
          { demand: 'Decide', groupKey: 'connection:failed' });
      }
    });
    return true;
  }

  /** A host that runs a BeagleTerm session server, so it can be a console machine. */
  function consoleKind(kind: string | null | undefined): 'wsl' | 'ssh' | null {
    const k = connectionKindFromString(kind ?? 'workspace');
    return k === 'wsl' || k === 'ssh' ? k : null;
  }

  /** Connects to a URI that is not a saved profile: into the console, else (an older daemon) a new desktop. */
  function connectUri(kind: string, uri: string, name: string) {
    const onFailed = kind === 'workspace' && onDiagnose ? () => onDiagnose(uri) : undefined;
    const onConnected = () => { void sessionStore.recordTypedHost(uri); };
    const machineKind = consoleKind(kind);
    if (machineKind && addToConsole({ kind: machineKind, uri, label: name, detail: machineKind === 'wsl' ? 'WSL' : 'SSH' }, { onFailed, onConnected })) {
      onClose();
      return;
    }
    const desktopId = desktopStore.createDesktop();
    desktopStore.createAndConnectProcess(desktopId, connectionKindFromString(kind), uri, name, { onConnected, onFailed, byUser: true });
    onClose();
  }

  function connectResolution(r: HostResolution) {
    if (!isConnectable(r)) return;
    connectUri(r.kind ?? 'workspace', r.uri, tabName(r));
  }

  function saveResolution(r: HostResolution) {
    const draft = draftFromResolution(r);
    if (!draft || !onManageConnections) return;
    onClose();
    onManageConnections(draft);
  }

  async function saveRecent(entry: ConnectionHistoryEntry, e: MouseEvent) {
    e.stopPropagation();
    if (!entry.sourceUri) return;
    const r = await resolveNow(entry.sourceUri);
    if (r) saveResolution(r);
  }

  /**
   * Enter in the Host box: nothing typed targets this computer in the current console; a saved profile's exact name
   * adds that profile's machine; anything else adds the host the box resolved, asking once more if the answer for
   * this text has not arrived yet.
   */
  async function handleHostKeydown(e: KeyboardEvent) {
    if (e.key !== 'Enter') return;
    e.preventDefault();
    const text = typed;
    if (!text) {
      createLocalDesktop();
      return;
    }
    const profile = sessionStore.profiles.find((p) => p.name.toLowerCase() === text.toLowerCase());
    if (profile) {
      connectAndCreate(profile.id);
      return;
    }
    const r = current ?? (await resolveNow(text));
    if (r && r.input === typed && isConnectable(r)) connectResolution(r);
  }

  const kindLabels: Record<string, string> = {
    ssh: 'SSH',
    wsl: 'WSL',
    docker: 'Docker',
    mosh: 'Mosh',
    psremote: 'PowerShell Remoting'
  };

  const kindOrder = ['ssh', 'mosh', 'wsl', 'psremote', 'docker'];

  let filteredByKind = $derived(() => {
    const byKind = sessionStore.profilesByKind;
    const result: { kind: string; label: string; profiles: ConnectionProfile[] }[] = [];
    for (const kind of kindOrder) {
      const profiles = byKind[kind];
      if (!profiles || profiles.length === 0) continue;
      const filtered = filter
        ? profiles.filter((p) => p.name.toLowerCase().includes(filter.toLowerCase()))
        : profiles;
      if (filtered.length > 0) {
        result.push({ kind, label: kindLabels[kind] ?? kind, profiles: filtered });
      }
    }
    return result;
  });

  let filteredRecent = $derived(() => {
    const entries = sessionStore.recentConnections;
    if (!entries || entries.length === 0) return [];
    const now = Date.now();
    return entries.slice(0, 5).map((entry) => {
      const elapsed = now - new Date(entry.usedAt).getTime();
      return { ...entry, relativeTime: formatRelativeTime(elapsed) };
    });
  });

  function formatRelativeTime(ms: number): string {
    const seconds = Math.floor(ms / 1000);
    if (seconds < 60) return 'just now';
    const minutes = Math.floor(seconds / 60);
    if (minutes < 60) return `${minutes}m ago`;
    const hours = Math.floor(minutes / 60);
    if (hours < 24) return `${hours}h ago`;
    const days = Math.floor(hours / 24);
    return `${days}d ago`;
  }

  /**
   * A saved profile: into the current console when it is a host with a session server (its connect goes through the
   * profile — auth method, identity files, alias), else (an older daemon, Docker, PowerShell remoting) a desktop
   * with a connected tab, as before.
   */
  function connectAndCreate(profileId: string) {
    const profile = sessionStore.profiles.find((p) => p.id === profileId);
    const machineKind = profile?.uri && profile.connectionKey ? consoleKind(profile.transportKind) : null;
    if (profile && machineKind && activeConsoleCli()) {
      onClose();
      void sessionStore.connectProfileIntoConsole(profileId).then((reply) => {
        if (!reply) return;
        if (!addToConsole({
          kind: machineKind, uri: reply.host, label: reply.name, detail: machineKind === 'wsl' ? 'WSL' : 'SSH',
          profileId, ...(profile.connectionKey ? { hostKey: profile.connectionKey } : {})
        })) {
          desktopStore.createAndConnectProcess(desktopStore.createDesktop(), machineKind, reply.host, reply.name, { profileId, byUser: true });
        }
      });
      return;
    }
    const newDesktopId = desktopStore.createDesktop();
    sessionStore.connectProfile(profileId, newDesktopId);
    onClose();
  }

  /**
   * Per-profile connection state lookup. Derived so each entry re-renders on
   * connection:stateChanged without any per-item subscription.
   * DESIGN-2: surfaces Connecting spinner, Failed(reason), and cancel.
   */
  function profileState(profile: ConnectionProfile): ConnectionState | undefined {
    return connectionStore.findConnectionStateForProfile(profile)?.state;
  }

  function profileConnectionKey(profile: ConnectionProfile): string | undefined {
    return connectionStore.findConnectionStateForProfile(profile)?.connectionKey;
  }

  function cancelProfileConnect(profile: ConnectionProfile, e: MouseEvent) {
    e.stopPropagation();
    const key = profileConnectionKey(profile);
    if (!key) return;
    connectionStore.cancelConnect(key);
    // A console machine connecting there is cancelled with it (its row says cancelled; its waiting commands fail).
    consoleStore.cancelledOn(key);
  }

  /**
   * A recent entry with no profile is a host typed into the Host box: it connects by its URI. It
   * used to be listed disabled, so a host someone had reached once could not be reached again
   * from here without typing it out.
   */
  function connectRecent(entry: ConnectionHistoryEntry) {
    if (entry.connectionProfileId) {
      connectAndCreate(entry.connectionProfileId);
    } else if (entry.sourceUri) {
      connectUri(entry.sourceKind, entry.sourceUri, entry.sourceUri.replace(/^[a-z]+:\/\//i, ''));
    }
  }

  /**
   * Enter on the empty Host box: this computer, into the current console (added if it is not one of its machines,
   * and targeted). With no console that can take it, a local desktop as before.
   */
  function createLocalDesktop() {
    if (!addToConsole({ kind: 'local', uri: '', label: 'This computer', detail: 'this computer' })) desktopStore.createDesktop();
    onClose();
  }

  function handleKeydown(e: KeyboardEvent) {
    if (e.key === 'Escape') {
      e.preventDefault();
      onClose();
    }
  }

  let popoverStyle = $derived(() => {
    // The "+ New" anchor lives at the top of the sidebar, so the popover drops
    // below it (expanded) or flies out to the right (collapsed).
    const left = collapsed
      ? anchorRect.right + 4
      : anchorRect.left;
    const top = collapsed
      ? anchorRect.top
      : anchorRect.bottom + 4;
    return `left: ${left}px; top: ${top}px;`;
  });
</script>

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="picker-backdrop" onclick={onClose} onkeydown={handleKeydown}>
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div
    class="picker-popover"
    style={popoverStyle()}
    onclick={(e) => e.stopPropagation()}
    onkeydown={handleKeydown}
  >
    <div class="picker-search">
      <input
        bind:this={hostEl}
        type="text"
        class="picker-filter host-input"
        data-testid="host-box"
        aria-label="Connect to a host"
        placeholder="Host, IP or user@host"
        bind:value={filter}
        onkeydown={handleHostKeydown}
        spellcheck="false"
        autocomplete="off"
      />
      {#if typed && current}
        {#if isConnectable(current)}
          {@const note = defaultUserNote(current)}
          <div class="host-resolved" data-testid="host-resolved" data-uri={current.uri}>
            <div class="host-target">&rarr; {resolutionTarget(current)}</div>
            <div class="host-source">{resolutionSource(current)}</div>
            {#if note}<div class="host-note" data-testid="host-default-user">{note}</div>{/if}
            <div class="host-actions">
              <button type="button" class="host-btn primary" data-testid="host-connect"
                onclick={() => connectResolution(current)}>Connect</button>
              {#if onDiagnose && current.kind === 'workspace'}
                <button type="button" class="host-btn" data-testid="host-test"
                  title="Check each step (reachable, host key, log in) without connecting"
                  onclick={() => { const uri = current.uri ?? ''; onClose(); if (uri) onDiagnose(uri); }}>Test</button>
              {/if}
              {#if onManageConnections && currentDraft}
                <button type="button" class="host-btn" data-testid="host-save"
                  onclick={() => saveResolution(current)}>Save as profile…</button>
              {/if}
            </div>
          </div>
        {:else if current.error}
          <div class="host-error" role="status" data-testid="host-error">{current.error}</div>
        {/if}
      {:else if !typed}
        <div class="host-hint">Enter alone runs the next command on this computer</div>
      {/if}
    </div>

    <button class="picker-item" data-testid="picker-this-computer" onclick={createLocalDesktop}>
      <span class="picker-item-name">This computer</span>
    </button>

    {#each filteredByKind() as group}
      <div class="picker-section-header">{group.label}</div>
      {#each group.profiles as profile}
        {@const cs = profileState(profile)}
        {@const isConnecting = !cs?.away && (cs?.state === 'connecting' || cs?.state === 'reconnecting')}
        {@const isFailed = cs?.state === 'failed'}
        <!-- role=button (not <button>) so the Cancel control can be a real nested
             <button> — a button cannot contain another button (invalid HTML / SSR
             hydration mismatch). Keyboard activation mirrors native button semantics. -->
        <div
          class="picker-item"
          class:is-connecting={isConnecting}
          class:is-failed={isFailed}
          role="button"
          tabindex="0"
          data-testid="connection-picker-item"
          data-profile-id={profile.id}
          data-connection-state={cs?.state ?? 'idle'}
          data-failure-reason={cs?.failureReason ?? ''}
          onclick={() => connectAndCreate(profile.id)}
          onkeydown={(e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); connectAndCreate(profile.id); } }}
        >
          {#if profile.color}
            <span class="picker-color-dot" style:background-color={profile.color}></span>
          {/if}
          <span class="picker-item-name">{profile.name}</span>
          {#if profile.hostname}
            <span class="picker-item-detail">{profile.hostname}</span>
          {:else if profile.distro}
            <span class="picker-item-detail">{profile.distro}</span>
          {:else if profile.container}
            <span class="picker-item-detail">{profile.container}</span>
          {/if}
          {#if isConnecting}
            <!-- The stage message, not the word "Connecting". Every transport reports named
                 stages (ssh:auth, bootstrap:upload, bridge:verify) and they already reach this
                 component on the connection state — the badge simply used to throw them away,
                 so a 60-second SSH bootstrap and a wedged handshake looked identical. -->
            <span
              class="picker-state-badge state-connecting"
              title={cs?.stageMessage ?? (cs?.state === 'reconnecting' ? 'Reconnecting' : 'Connecting')}
            >
              <span class="spinner" aria-hidden="true"></span>
              <span class="state-label">
                {cs?.stageMessage ?? (cs?.state === 'reconnecting' ? 'Reconnecting' : 'Connecting')}
              </span>
            </span>
            <!-- svelte-ignore a11y_consider_explicit_label -->
            <button
              type="button"
              class="picker-cancel"
              data-testid="connection-cancel"
              title="Cancel connection"
              onclick={(e) => cancelProfileConnect(profile, e)}
            >×</button>
          {:else if cs?.away}
            <!-- Long absent and probed quietly: a fact, not progress, so no spinner. Opening it tries now. -->
            <span class="picker-state-badge" data-testid="picker-host-away">{awayPhrases(cs).join(' · ')}</span>
          {:else if isFailed}
            <span
              class="picker-state-badge state-failed"
              data-testid="connection-failed-reason"
              title={cs ? formatFailureReason(cs) : 'Failed'}
            >
              {cs ? formatFailureReason(cs) : 'Failed'}
            </span>
          {/if}
        </div>
        <!-- The trail sits OUTSIDE the item row, which is a single nowrap flex line. A connect
             that is taking a while explains itself here: which stages are done, how long each
             took, and how long the current one has been running. Kept after a failure too —
             that is exactly when "where did it get to" is the question. -->
        {#if (isConnecting || isFailed) && cs?.stages?.length}
          <div class="picker-item-progress">
            <ConnectionProgressDetail stages={cs.stages} live={isConnecting} limit={4} />
          </div>
        {/if}
      {/each}
    {/each}

    {#if suggestions.length > 0}
      <div class="picker-section-header">Hosts</div>
      {#each suggestions as h (h.uri ?? h.kind + ':' + h.name)}
        <button
          class="picker-item"
          data-testid="host-suggestion"
          title={h.uri}
          onclick={() => h.uri && connectUri(h.kind, h.uri, h.name)}
        >
          <span class="picker-item-name">{h.name}</span>
          <span class="picker-item-detail">{sourceLabel(h)}</span>
        </button>
      {/each}
    {/if}

    {#if filteredRecent().length > 0}
      <div class="picker-section-header">Recent</div>
      {#each filteredRecent() as entry}
        {@const usable = !!entry.connectionProfileId || !!entry.sourceUri}
        <!-- role=button so a nested Save button is valid HTML (see the profile rows above). -->
        <div
          class="picker-item"
          class:disabled={!usable}
          role="button"
          tabindex={usable ? 0 : -1}
          aria-disabled={!usable}
          data-testid="recent-item"
          onclick={() => usable && connectRecent(entry)}
          onkeydown={(e) => { if (usable && (e.key === 'Enter' || e.key === ' ')) { e.preventDefault(); connectRecent(entry); } }}
        >
          <span class="picker-item-name">{entry.label ?? entry.sourceKind}</span>
          {#if !entry.connectionProfileId && entry.sourceUri && onManageConnections}
            <button type="button" class="host-btn small" data-testid="recent-save" title="Save as a named profile"
              onclick={(e) => void saveRecent(entry, e)}>Save…</button>
          {/if}
          <span class="picker-item-time"><When at={entry.usedAt}>{entry.relativeTime}</When></span>
        </div>
      {/each}
    {/if}

    {#if onManageConnections}
      <div class="picker-divider"></div>
      <button
        class="picker-item manage-item"
        onclick={() => { onClose(); onManageConnections?.(); }}
      >
        <span class="picker-item-name">Manage Connections...</span>
      </button>
    {/if}
  </div>
</div>

<style>
  .picker-backdrop {
    position: fixed;
    inset: 0;
    z-index: 9999;
  }

  .picker-popover {
    position: fixed;
    min-width: 260px;
    max-width: 340px;
    max-height: 420px;
    overflow-y: auto;
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    box-shadow: 0 4px 12px var(--scrim-overlay);
    padding: 4px 0;
    z-index: 10000;
  }

  .picker-search {
    padding: 4px 8px 6px;
  }

  .host-resolved,
  .host-error,
  .host-hint {
    padding: 4px 2px 0;
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.72);
    white-space: normal;
    overflow-wrap: anywhere;
  }

  .host-target {
    color: var(--fg-primary);
  }

  .host-source,
  .host-hint {
    color: var(--fg-muted);
  }

  .host-note {
    color: var(--intent-warning, var(--fg-muted));
  }

  .host-error {
    color: var(--intent-error);
  }

  .host-actions {
    display: flex;
    gap: 6px;
    padding-top: 4px;
  }

  .host-btn {
    padding: 2px 8px;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    background: transparent;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.72);
    cursor: pointer;
    flex-shrink: 0;
  }

  .host-btn.primary {
    background: var(--accent-blue);
    border-color: var(--accent-blue);
    color: var(--bg-primary);
  }

  .host-btn.small {
    padding: 0 6px;
  }

  .host-btn:hover {
    filter: brightness(1.1);
  }

  .picker-filter {
    width: 100%;
    padding: 4px 6px;
    background: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.8);
    outline: none;
  }

  .picker-filter:focus {
    border-color: var(--accent-blue);
  }

  .picker-section-header {
    padding: 6px 10px 2px;
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.7);
    color: var(--fg-muted);
    text-transform: uppercase;
    letter-spacing: 0.5px;
  }

  .picker-item {
    display: flex;
    align-items: center;
    gap: 6px;
    width: 100%;
    padding: 5px 10px;
    background: transparent;
    border: none;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.8);
    text-align: left;
    cursor: pointer;
    white-space: nowrap;
    overflow: hidden;
  }

  .picker-item:hover:not(:disabled) {
    background: var(--bg-hover, var(--bg-tertiary));
  }

  .picker-item.disabled {
    opacity: 0.4;
    cursor: default;
  }

  .picker-color-dot {
    width: 6px;
    height: 6px;
    border-radius: 50%;
    flex-shrink: 0;
  }

  .picker-item-name {
    flex: 1;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .picker-item-detail {
    color: var(--fg-muted);
    font-size: calc(var(--font-size) * 0.75);
    flex-shrink: 0;
  }

  .picker-item-time {
    color: var(--fg-muted);
    font-size: calc(var(--font-size) * 0.7);
    flex-shrink: 0;
  }

  .picker-divider {
    height: 1px;
    background: var(--border-color);
    margin: 4px 0;
  }

  .manage-item {
    color: var(--fg-muted);
    font-style: italic;
  }

  .manage-item:hover {
    color: var(--fg-primary);
  }

  .picker-item-progress {
    padding: 2px 10px 6px 26px;
  }

  /* The message is the part that must give way, not the spinner beside it. */
  .state-label {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .picker-state-badge {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    padding: 1px 6px;
    border-radius: 3px;
    font-size: calc(var(--font-size) * 0.7);
    /* Was flex-shrink:0 with a 140px cap, sized for the single word "Connecting". The badge now
       carries a live stage message ("Uploading session server... 12MB / 30MB (40%)"), so it
       takes the row's slack and ellipsises instead of forcing the row to overflow. */
    flex: 0 1 auto;
    min-width: 0;
    max-width: 260px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    white-space: nowrap;
  }

  .state-connecting {
    background: var(--bg-tertiary);
    color: var(--fg-muted);
  }

  .state-failed {
    background: var(--intent-error-bg);
    color: var(--intent-error);
  }

  .spinner {
    display: inline-block;
    width: 8px;
    height: 8px;
    border: 1.5px solid var(--fg-muted);
    border-top-color: transparent;
    border-radius: 50%;
    animation: spin 0.8s linear infinite;
  }

  @keyframes spin {
    to {
      transform: rotate(360deg);
    }
  }

  .picker-cancel {
    background: transparent;
    border: none;
    color: var(--fg-muted);
    font-size: calc(var(--font-size) * 1.1);
    line-height: 1;
    padding: 0 4px;
    cursor: pointer;
    border-radius: 3px;
    flex-shrink: 0;
  }

  .picker-cancel:hover {
    background: color-mix(in srgb, var(--intent-error) 20%, transparent);
    color: var(--intent-error);
  }

  .picker-item.is-connecting {
    opacity: 0.8;
  }

</style>
