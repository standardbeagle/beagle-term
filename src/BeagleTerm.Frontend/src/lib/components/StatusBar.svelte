<script lang="ts">
  import { processTitle } from '$lib/stores/process-title';
  import type { Snippet } from 'svelte';
  import { environmentStore } from '$lib/stores/environment.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { connectionStore, remoteConnectionKey } from '$lib/stores/connection.svelte';
  import { hostReconnect } from '$lib/utils/connection-summary';
  import { getConnectionKind } from '$lib/utils/source';
  import { hostLabelOf, hostTitleOf } from '$lib/utils/host-name';
  import { managerConnectionKey } from '$lib/utils/connection';
  import type { ConnectionKind } from '$lib/types/session-models';

  interface Props {
    rightSlot?: Snippet;
    onOpenConnectionPicker?: () => void;
    onOpenProcessPicker?: () => void;
  }

  let {
    rightSlot,
    onOpenConnectionPicker,
    onOpenProcessPicker
  }: Props = $props();

  // GUI↔backend transport link. Distinct from the per-host connection indicator
  // below: that one describes which host the foreground process runs on, this one
  // describes whether the GUI can still reach the backend at all. Without it a dead
  // backend was indistinguishable from a healthy one — the UI kept reporting the
  // last-known host and accepted input that could never be delivered.
  const bridgeStatus = $derived(connectionStore.bridgeStatus);
  const bridgeDown = $derived(bridgeStatus !== 'connected');

  // PTY status derived values
  const activePtyProcess = $derived(desktopStore.activePtyProcess);
  const backgroundedCount = $derived(desktopStore.backgroundedPtyProcesses.length);

  // Active foreground process
  const foregroundProcess = $derived(desktopStore.activeForegroundProcess);

  // Per-session env: scoped to the active process's PS session.
  // NOTE: cwd + git branch moved to the command input (CommandInput.svelte) —
  // they're prompt context, not global status. This still reads env for the
  // PowerShell version shown on the right.
  const activeEnv = $derived(environmentStore.getInfo(foregroundProcess?.sessionId));

  // Connection indicator: derive kind, label, and color from foreground process
  const connectionKind = $derived<ConnectionKind>(getConnectionKind(foregroundProcess?.sessionManagerId));
  // The host by THE host-name rule (`hostLabelOf`): the computer's name, never the address or the
  // URI the connection was made with. Local is named too, so the indicator reads the same everywhere.
  const connectionHost = $derived.by((): { label: string; title: string } => {
    const proc = foregroundProcess;
    const sm = proc?.sessionManagerId ? sessionManagerStore.getSessionManager(proc.sessionManagerId) : undefined;
    const key = sm ? managerConnectionKey(sm) : 'local';
    if (sm?.connectionKind === 'docker' || !key) {
      const fallback = sm?.connectionKind === 'docker' ? 'container' : 'remote';
      return { label: sm?.hostLabel ?? fallback, title: sm?.hostLabel ?? fallback };
    }
    return { label: hostLabelOf(key, sm?.hostLabel), title: hostTitleOf(key, sm?.hostLabel) };
  });
  const connectionLabel = () => connectionHost.label;

  // Session manager state for the foreground process
  const activeSmState = $derived(
    foregroundProcess ? sessionManagerStore.getStateForProcess(foregroundProcess) : undefined
  );
  const activeSessionManagerId = $derived(foregroundProcess?.sessionManagerId);

  const connectionDotClass = $derived(() => {
    if (activeSmState) {
      if (activeSmState === 'reconnecting') return 'dot-yellow';
      if (activeSmState === 'disconnected' || activeSmState === 'failed') return 'dot-red';
    }
    switch (connectionKind) {
      case 'ssh': return 'dot-blue';
      case 'wsl': return 'dot-purple';
      case 'docker': return 'dot-cyan';
      default: return 'dot-green';
    }
  });

  const isRemote = $derived(connectionKind !== 'local');
  const isDisconnected = $derived(
    activeSmState === 'disconnected' || activeSmState === 'failed'
  );
  const isReconnecting = $derived(activeSmState === 'reconnecting');

  // Connection status message for tooltip
  const connectionMessage = $derived(() => {
    if (!activeSmState) return '';
    switch (activeSmState) {
      case 'reconnecting':
        return `Reconnecting...`;
      case 'disconnected':
        return `Disconnected`;
      case 'failed':
        return `Connection failed`;
      default:
        return '';
    }
  });

  // Process switcher: compact summary of current desktop's processes
  const processCount = $derived(desktopStore.activeDesktop?.processes.length ?? 0);
  const processLabel = $derived(() => {
    const proc = foregroundProcess;
    if (!proc) return '';
    const typeLabel = proc.type === 'pty' ? `${proc.command} (PTY)` : processTitle(proc);
    if (processCount <= 1) return typeLabel;
    return `${typeLabel} \u00B7 ${processCount} procs`;
  });

  /**
   * Toggle between PTY terminal and rich terminal.
   * If PTY is active, background it. If backgrounded sessions exist, foreground the first one.
   */
  function handlePtyClick() {
    if (activePtyProcess?.sessionId) {
      desktopStore.backgroundPtySession(activePtyProcess.sessionId);
    } else if (backgroundedCount > 0) {
      const firstBackgrounded = desktopStore.backgroundedPtyProcesses[0];
      if (firstBackgrounded?.sessionId) {
        desktopStore.foregroundPtySession(firstBackgrounded.sessionId);
      }
    }
  }

  // The same reconnect the banner and the rail press (connection-summary): one per host in flight.
  const hostActs = hostReconnect();
  const activeHostKey = $derived(remoteConnectionKey(activeSessionManagerId));
  const reconnectInFlight = $derived(!!activeHostKey && hostActs.isReconnecting(activeHostKey));

  function handleReconnect() {
    if (!activeSessionManagerId) return;
    if (activeHostKey) void hostActs.reconnectHost(activeHostKey, activeSessionManagerId);
    else sessionManagerStore.reconnect(activeSessionManagerId);
  }

  function handleDisconnect() {
    if (!activeSessionManagerId) return;
    if (activeHostKey) hostActs.cancelHost(activeHostKey, activeSessionManagerId);
    else sessionManagerStore.cancelReconnect(activeSessionManagerId);
  }
</script>

<footer class="status-bar">
  <div class="left">
    {#if bridgeDown}
      <span
        class="item bridge-status"
        class:reconnecting={bridgeStatus === 'connecting'}
        role="status"
        title={bridgeStatus === 'connecting'
          ? 'Reconnecting to the BeagleTerm backend — commands cannot run until the link is restored.'
          : 'Disconnected from the BeagleTerm backend — commands cannot run until the link is restored.'}
      >
        <span class="bridge-dot"></span>
        {bridgeStatus === 'connecting' ? 'Reconnecting…' : 'Backend disconnected'}
      </span>
      <span class="separator">|</span>
    {/if}
    <button
      class="item connection-indicator"
      onclick={onOpenConnectionPicker}
      title={connectionMessage() || `${connectionKind}: ${connectionHost.title}`}
    >
      <span class="connection-dot {connectionDotClass()}"></span>
      <span class="connection-label">{connectionLabel()}</span>
    </button>
    {#if isReconnecting}
      <span class="separator">|</span>
      <span class="item connection-warning">
        {connectionMessage()}
      </span>
    {/if}
    {#if isDisconnected && isRemote}
      <span class="separator">|</span>
      <button class="item reconnect-btn" onclick={handleReconnect} title="Reconnect" disabled={reconnectInFlight}>
        {reconnectInFlight ? 'Reconnecting…' : 'Reconnect'}
      </button>
    {/if}
  </div>

  <div class="center">
    {#if processCount > 0}
      <button
        class="item process-switcher"
        onclick={onOpenProcessPicker}
        title="Switch process (Ctrl+Shift+P)"
      >
        <span class="process-label">{processLabel()}</span>
        {#if processCount > 1}
          <span class="process-count">{processCount}</span>
        {/if}
      </button>
    {/if}
  </div>

  <div class="right">
    {#if activePtyProcess || backgroundedCount > 0}
      <button
        class="item pty-status"
        class:active={activePtyProcess !== null}
        class:backgrounded={activePtyProcess === null && backgroundedCount > 0}
        onclick={handlePtyClick}
        title={activePtyProcess
          ? `Click to background PTY session (PID: ${activePtyProcess.pid})`
          : `Click to foreground PTY session (${backgroundedCount} backgrounded)`}
      >
        <span class="pty-icon">&gt;</span>
        {#if activePtyProcess}
          <span class="pty-label">PTY: {activePtyProcess.command}</span>
          <span class="pty-pid">[{activePtyProcess.pid}]</span>
        {:else}
          <span class="pty-label">PTY</span>
        {/if}
        {#if backgroundedCount > 0}
          <span class="pty-badge">{backgroundedCount}</span>
        {/if}
      </button>
      <span class="separator">|</span>
    {/if}
    {#if isReconnecting}
      <button
        class="item disconnect-btn"
        onclick={handleDisconnect}
        title="Cancel reconnection"
      >
        Cancel
      </button>
      <span class="separator">|</span>
    {/if}
    <button
      class="item new-session-btn"
      onclick={onOpenConnectionPicker}
      title="New session"
    >
      + New
    </button>
    <span class="separator">|</span>
    {#if desktopStore.isExecuting}
      <span class="item executing">
        <span class="dot"></span>
        Running
      </span>
    {/if}
    <span class="item ps-version">
      PS {activeEnv?.powerShellVersion ?? '...'}
    </span>
    {#if rightSlot}
      {@render rightSlot()}
    {/if}
  </div>
</footer>

<style>
  .status-bar {
    display: flex;
    justify-content: space-between;
    align-items: center;
    padding: var(--spacing-xs) var(--spacing-md);
    background-color: var(--bg-tertiary);
    border-top: 1px solid var(--border-color);
    font-size: 0.85em;
    color: var(--fg-secondary);
    min-height: 24px;
    /* A tablet's maximized window is narrower than everything the bar can hold. What does not fit
       is clipped here rather than overflowing the window, which made the whole page pannable. */
    min-width: 0;
    overflow-x: clip;
  }

  .left,
  .center,
  .right {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
  }

  /* The left side holds the only free text (a reconnect message), so it is the side that gives. */
  .left {
    min-width: 0;
  }

  .center {
    flex-shrink: 0;
  }

  .separator {
    color: var(--border-color);
  }

  .item {
    display: flex;
    align-items: center;
    gap: 4px;
  }

  .executing {
    color: var(--accent-yellow);
  }

  .dot {
    width: 6px;
    height: 6px;
    background-color: var(--accent-yellow);
    border-radius: 50%;
    animation: pulse 1s ease-in-out infinite;
  }

  @keyframes pulse {
    0%,
    100% {
      opacity: 1;
    }
    50% {
      opacity: 0.4;
    }
  }

  .ps-version {
    color: var(--fg-muted);
  }

  /* GUI↔backend transport link — only rendered while the link is down. */
  .bridge-status {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    color: var(--intent-error);
    font-weight: 600;
  }

  .bridge-status.reconnecting {
    color: var(--intent-warning);
  }

  .bridge-dot {
    display: inline-block;
    width: 6px;
    height: 6px;
    border-radius: 50%;
    flex-shrink: 0;
    background-color: currentColor;
    animation: pulse 1s ease-in-out infinite;
  }

  /* Connection indicator */
  .connection-indicator {
    padding: 2px 6px;
    border: none;
    border-radius: 3px;
    background-color: transparent;
    color: var(--fg-secondary);
    font-size: inherit;
    font-family: inherit;
    cursor: pointer;
    transition: background-color 0.15s ease;
  }

  .connection-indicator:hover {
    background-color: var(--bg-secondary);
  }

  .connection-dot {
    display: inline-block;
    width: 6px;
    height: 6px;
    border-radius: 50%;
    flex-shrink: 0;
  }

  .dot-green {
    background-color: var(--intent-success);
  }

  .dot-blue {
    background-color: var(--intent-info);
  }

  .dot-purple {
    background-color: var(--category-accent);
  }

  .dot-cyan {
    background-color: var(--accent-cyan);
  }

  .dot-yellow {
    background-color: var(--intent-warning);
    animation: pulse 1s ease-in-out infinite;
  }

  .dot-red {
    background-color: var(--intent-error);
  }

  .connection-label {
    max-width: 160px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .connection-warning {
    color: var(--intent-warning);
    font-size: 0.9em;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .reconnect-btn,
  .disconnect-btn,
  .new-session-btn {
    padding: 2px 6px;
    border: none;
    border-radius: 3px;
    background-color: transparent;
    color: var(--fg-secondary);
    font-size: inherit;
    font-family: inherit;
    cursor: pointer;
    transition: background-color 0.15s ease;
  }

  .reconnect-btn:hover,
  .disconnect-btn:hover,
  .new-session-btn:hover {
    background-color: var(--bg-secondary);
  }

  .reconnect-btn {
    color: var(--intent-warning);
  }

  .disconnect-btn {
    color: var(--fg-muted);
  }

  .new-session-btn {
    color: var(--intent-success);
  }

  /* Process switcher */
  .process-switcher {
    padding: 2px 6px;
    border: none;
    border-radius: 3px;
    background-color: transparent;
    color: var(--fg-secondary);
    font-size: inherit;
    font-family: inherit;
    cursor: pointer;
    transition: background-color 0.15s ease;
  }

  .process-switcher:hover {
    background-color: var(--bg-secondary);
  }

  .process-label {
    max-width: 200px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .process-count {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    min-width: 16px;
    height: 16px;
    padding: 0 4px;
    border-radius: 8px;
    background-color: var(--fg-muted);
    color: var(--bg-primary);
    font-size: 0.75em;
    font-weight: bold;
    line-height: 1;
  }

  /* PTY Status Indicator */
  .pty-status {
    display: flex;
    align-items: center;
    gap: 4px;
    padding: 2px 6px;
    border: none;
    border-radius: 3px;
    background-color: transparent;
    color: var(--fg-secondary);
    font-size: inherit;
    font-family: inherit;
    cursor: pointer;
    transition:
      background-color 0.15s ease,
      color 0.15s ease;
  }

  .pty-status:hover {
    background-color: var(--bg-secondary);
  }

  .pty-status:active {
    background-color: var(--bg-primary);
  }

  .pty-status.active {
    color: var(--accent-cyan);
  }

  .pty-status.backgrounded {
    color: var(--accent-yellow);
  }

  .pty-icon {
    font-family: monospace;
    font-weight: bold;
    font-size: 1.1em;
  }

  .pty-label {
    max-width: 150px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .pty-pid {
    color: var(--fg-muted);
    font-family: monospace;
    font-size: 0.9em;
  }

  .pty-badge {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    min-width: 16px;
    height: 16px;
    padding: 0 4px;
    border-radius: 8px;
    background-color: var(--accent-cyan);
    color: var(--bg-primary);
    font-size: 0.75em;
    font-weight: bold;
    line-height: 1;
  }

  .pty-status.backgrounded .pty-badge {
    background-color: var(--accent-yellow);
  }
</style>
