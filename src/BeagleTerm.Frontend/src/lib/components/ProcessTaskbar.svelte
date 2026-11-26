<script lang="ts">
  import { tick } from 'svelte';
  import type { Desktop, ProcessState } from '$lib/types/desktop';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { uriHost } from '$lib/utils/source';
  import { dockStore } from '$lib/stores/dock.svelte';
  import { clearActionFor } from '$lib/stores/process-clear';
  import ContextMenu from './ContextMenu.svelte';
  import type { ContextMenuItem } from './ContextMenu.svelte';
  import StateRing from './StateRing.svelte';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { AGENT_CHAT_KIND_NAME } from '$lib/stores/desktop-overlay.svelte';
  import { chatActivityState } from '$lib/stores/ai-chat.svelte';
  import { activityClock } from '$lib/stores/activity-clock.svelte';

  // An agent process's tab shows its chat's ring, the one the chat itself shows.
  const overlayManager = getOverlayManager();
  function chatOf(processId: string) {
    return overlayManager?.overlayStates.get(desktop.id)?.chatForProcess(processId);
  }

  interface Props {
    desktop: Desktop;
    onForeground: (processId: string) => void;
    onKill: (processId: string) => void;
    onNewProcess: () => void;
  }

  let { desktop, onForeground, onKill, onNewProcess }: Props = $props();

  let clockTick = $state(0);

  $effect(() => {
    const id = setInterval(() => { clockTick++; }, 1000);
    return () => clearInterval(id);
  });

  // Inline rename state
  let renamingProcessId = $state<string | null>(null);
  let renameInputValue = $state('');

  function startRename(processId: string, currentName: string) {
    renamingProcessId = processId;
    renameInputValue = currentName;
    tick().then(() => {
      const input = document.querySelector('.process-rename-input') as HTMLInputElement;
      input?.focus();
      input?.select();
    });
  }

  function commitRename(processId: string) {
    const trimmed = renameInputValue.trim();
    if (trimmed) {
      desktopStore.renameProcess(desktop.id, processId, trimmed);
    }
    renamingProcessId = null;
  }

  function cancelRename() {
    renamingProcessId = null;
  }

  function handleRenameKeydown(e: KeyboardEvent, processId: string) {
    if (e.key === 'Enter') {
      e.preventDefault();
      commitRename(processId);
    } else if (e.key === 'Escape') {
      e.preventDefault();
      cancelRename();
    }
  }

  const stateIcons: Record<ProcessState, string> = {
    running: '\u25CF',
    backgrounded: '\u25CB',
    suspended: '\u2016',
    detached: '\u25CC',
    exited: '\u00D7',
  };

  function stateIcon(state: ProcessState): string {
    return stateIcons[state];
  }

  function formatDuration(startedAt: string): string {
    void clockTick;
    const seconds = Math.floor((Date.now() - new Date(startedAt).getTime()) / 1000);
    if (seconds < 0) return '0:00';
    const h = Math.floor(seconds / 3600);
    const m = Math.floor((seconds % 3600) / 60);
    const s = seconds % 60;
    if (h > 0) return `${h}:${String(m).padStart(2, '0')}:${String(s).padStart(2, '0')}`;
    return `${m}:${String(s).padStart(2, '0')}`;
  }

  let contextMenu = $state<{ x: number; y: number; items: ContextMenuItem[] } | null>(null);

  function handleProcessContextMenu(e: MouseEvent, processId: string) {
    e.preventDefault();
    const proc = desktop.processes.find(p => p.id === processId);
    if (!proc) return;

    const docked = dockStore.isDocked(desktop.id, processId);

    // Docking is available for every process, local included. Detach below is not: it is a
    // remote-transport action, and the menu used to return early for local processes, which
    // is why this list is built up rather than declared whole.
    const items: ContextMenuItem[] = [
      {
        label: docked ? 'Restore from dock' : 'Dock to right rail',
        action: () => {
          dockStore.toggle(desktop.id, processId);
          // Restoring should also bring it forward — otherwise it returns to the desktop
          // without being visible, which reads as nothing having happened.
          if (docked) onForeground(processId);
        }
      }
    ];

    if (sessionManagerStore.isRemoteProcess(proc)) {
      const smState = sessionManagerStore.getStateForProcess(proc);
      const alreadyDisconnected = smState === 'disconnected' || smState === 'failed';
      items.push({
        label: 'Detach',
        disabled: alreadyDisconnected,
        action: () => {
          if (proc.sessionManagerId) {
            sessionManagerStore.disconnect(proc.sessionManagerId);
          }
        }
      });
    }

    // Always offered. The only way to end a tab used to be a middle-click nobody would guess, so a
    // tab stuck on "Connecting..." (a host that never answers) sat there for the whole connect
    // deadline with nothing on screen to stop it. Closing a connecting tab abandons its connect:
    // the stub goes now, and a session that lands later is released (createAndConnectProcess).
    items.push({
      label: proc.type === 'agent' ? 'Close (ends the agent)'
        : proc.connectionStatus === 'Connecting...' ? 'Cancel connection and close' : 'Close',
      action: () => onKill(processId)
    });

    contextMenu = { x: e.clientX, y: e.clientY, items };
  }

  let shouldShow = $derived(
    desktop.processes.length > 1 || desktop.processes.some(p => p.state === 'backgrounded')
  );
</script>

{#if shouldShow}
<div class="process-taskbar">
  {#each desktop.processes as process (process.id)}
    {@const procSm = process.sessionManagerId ? sessionManagerStore.getSessionManager(process.sessionManagerId) : undefined}
    {@const smState = sessionManagerStore.getStateForProcess(process)}
    {@const isDisconnected = smState === 'disconnected' || smState === 'failed'}
    {@const procHostname = procSm?.connectionUri ? uriHost(procSm.connectionUri) : undefined}
    {@const procKind = procSm?.connectionKind}
    {@const clear = clearActionFor(desktop.id, process.id)}
    <span class="process-tab-group" class:active={process.id === desktop.foregroundProcessId}>
    <button
      class="process-tab"
      class:active={process.id === desktop.foregroundProcessId}
      class:exited={process.state === 'exited'}
      class:disconnected={isDisconnected}
      onclick={() => onForeground(process.id)}
      ondblclick={() => startRename(process.id, process.name)}
      onauxclick={(e) => { if (e.button === 1) { e.preventDefault(); onKill(process.id); }}}
      oncontextmenu={(e) => handleProcessContextMenu(e, process.id)}
      title={isDisconnected ? 'Disconnected' : 'Double-click to rename'}
      data-testid="process-tab"
      data-process-type={process.type}
      data-process-id={process.id}
    >
      {#if process.type === 'agent'}
        {@const chat = chatOf(process.id)}
        <StateRing state={chat ? chatActivityState(chat.session, activityClock.now) : 'disconnected'} announce={false} />
      {:else}
        <span class="state-indicator">{stateIcon(process.state)}</span>
      {/if}
      {#if renamingProcessId === process.id}
        <input
          class="process-rename-input"
          type="text"
          bind:value={renameInputValue}
          onblur={() => commitRename(process.id)}
          onkeydown={(e) => handleRenameKeydown(e, process.id)}
          onclick={(e) => e.stopPropagation()}
          spellcheck="false"
        />
      {:else}
        <span class="process-name">{process.name}</span>
      {/if}
      {#if process.type === 'agent' && process.agentKind}
        <span class="process-source">{AGENT_CHAT_KIND_NAME[process.agentKind]}</span>
      {:else if procKind && procKind !== 'local' && procHostname}
        <span class="process-source">@{procHostname}</span>
      {/if}
      <span class="process-duration">{formatDuration(process.startedAt)}</span>
    </button>
    {#if clear}
      <!-- Only for what is already gone (process-clear.ts) — never a stop, so it is never on a
           running process's tab. -->
      <button type="button" class="process-tab-clear" data-testid="process-tab-clear"
        title={clear.label} aria-label={`${clear.label}: ${process.name}`}
        onclick={clear.run}>&#215;</button>
    {/if}
    </span>
  {/each}
  <button class="new-process-btn" onclick={onNewProcess} title="New process">+</button>
</div>
{/if}

{#if contextMenu}
  <ContextMenu
    items={contextMenu.items}
    x={contextMenu.x}
    y={contextMenu.y}
    onClose={() => { contextMenu = null; }}
  />
{/if}

<style>
  .process-taskbar {
    display: flex;
    align-items: stretch;
    height: 28px;
    padding: 0 8px;
    background-color: var(--bg-secondary);
    border-top: 1px solid var(--border-color);
    font-size: 12px;
    gap: 2px;
    overflow-x: auto;
    user-select: none;
    flex-shrink: 0;
  }

  .process-tab {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 2px 10px;
    background: transparent;
    border: none;
    border-top: 2px solid transparent;
    cursor: pointer;
    white-space: nowrap;
    color: var(--fg-muted);
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.85);
    transition: color 0.1s, border-color 0.1s;
  }

  .process-tab-group {
    display: flex;
    align-items: stretch;
  }

  .process-tab-clear {
    display: flex;
    align-items: center;
    padding: 0 6px 0 0;
    margin-left: -4px;
    background: transparent;
    border: none;
    border-top: 2px solid transparent;
    color: var(--fg-muted);
    font-size: 13px;
    cursor: pointer;
  }

  .process-tab-group.active .process-tab-clear {
    border-top-color: var(--accent-green);
  }

  .process-tab-clear:hover,
  .process-tab-clear:focus-visible {
    color: var(--intent-error);
  }

  .process-tab:hover {
    color: var(--fg-primary);
    background-color: var(--bg-hover, var(--bg-tertiary));
  }

  .process-tab.active {
    color: var(--fg-primary);
    border-top-color: var(--accent-green);
  }

  .process-tab.exited {
    opacity: 0.5;
  }

  .process-tab.disconnected {
    opacity: 0.45;
    border-top-color: var(--intent-error);
  }

  .process-tab.disconnected .state-indicator {
    color: var(--intent-error);
  }

  .state-indicator {
    font-size: 8px;
    line-height: 1;
  }

  .process-name {
    font-weight: 500;
    overflow: hidden;
    text-overflow: ellipsis;
    max-width: 120px;
  }

  .process-source {
    color: var(--fg-muted);
  }

  .process-duration {
    color: var(--fg-muted);
    font-variant-numeric: tabular-nums;
  }

  .new-process-btn {
    display: flex;
    align-items: center;
    justify-content: center;
    padding: 4px 8px;
    margin-left: auto;
    background: transparent;
    border: none;
    color: var(--fg-muted);
    font-size: 16px;
    cursor: pointer;
    transition: color 0.1s;
  }

  .new-process-btn:hover {
    color: var(--accent-green);
  }

  .process-rename-input {
    background: var(--bg-primary);
    border: 1px solid var(--accent-green);
    border-radius: 2px;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: inherit;
    padding: 0 4px;
    width: 80px;
    outline: none;
  }
</style>
