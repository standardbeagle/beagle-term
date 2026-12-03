<script lang="ts">
  import { sessionStore } from '$lib/stores/session.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import {
    connectionStore,
    formatFailureReason,
    type ConnectionState
  } from '$lib/stores/connection.svelte';
  import type { ConnectionProfile, ConnectionHistoryEntry } from '$lib/types';
  import ConnectionProgressDetail from '$lib/components/ConnectionProgressDetail.svelte';

  interface Props {
    anchorRect: DOMRect;
    collapsed: boolean;
    onClose: () => void;
    onManageConnections?: () => void;
  }

  let { anchorRect, collapsed, onClose, onManageConnections }: Props = $props();

  let filter = $state('');

  const kindLabels: Record<string, string> = {
    ssh: 'SSH',
    wsl: 'WSL',
    docker: 'Docker',
    psremote: 'PowerShell Remoting'
  };

  const kindOrder = ['ssh', 'wsl', 'psremote', 'docker'];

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

  function connectAndCreate(profileId: string) {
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
    if (key) connectionStore.cancelConnect(key);
  }

  function connectRecent(entry: ConnectionHistoryEntry) {
    if (entry.connectionProfileId) {
      connectAndCreate(entry.connectionProfileId);
    }
  }

  function createLocalDesktop() {
    desktopStore.createDesktop();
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
    {#if sessionStore.profiles.length > 3}
      <div class="picker-search">
        <input
          type="text"
          class="picker-filter"
          placeholder="Filter..."
          bind:value={filter}
          spellcheck="false"
        />
      </div>
    {/if}

    <button class="picker-item" onclick={createLocalDesktop}>
      <span class="picker-item-name">Local Terminal</span>
    </button>

    {#each filteredByKind() as group}
      <div class="picker-section-header">{group.label}</div>
      {#each group.profiles as profile}
        {@const cs = profileState(profile)}
        {@const isConnecting = cs?.state === 'connecting' || cs?.state === 'reconnecting'}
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

    {#if filteredRecent().length > 0}
      <div class="picker-section-header">Recent</div>
      {#each filteredRecent() as entry}
        <button
          class="picker-item"
          class:disabled={!entry.connectionProfileId}
          disabled={!entry.connectionProfileId}
          onclick={() => connectRecent(entry)}
        >
          <span class="picker-item-name">{entry.sourceUri ?? entry.sourceKind}</span>
          <span class="picker-item-time">{entry.relativeTime}</span>
        </button>
      {/each}
    {/if}

    {#if onManageConnections}
      <div class="picker-divider"></div>
      <button
        class="picker-item manage-item"
        onclick={() => { onClose(); onManageConnections(); }}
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
    min-width: 180px;
    max-width: 280px;
    max-height: 320px;
    overflow-y: auto;
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    box-shadow: 0 4px 12px var(--scrim-overlay);
    padding: 4px 0;
    z-index: 10000;
  }

  .picker-search {
    padding: 4px 8px;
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
