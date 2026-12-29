<script lang="ts">
  import { processTitle } from '$lib/stores/process-title';
  import type { Desktop, DesktopProcess, ProcessState } from '$lib/types/desktop';
  import { consoleConnecting, consoleMachine, isConsole } from '$lib/stores/console-identity';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { processRingState } from '$lib/stores/process-identity';
  import { paneTileState } from '$lib/utils/tile-header';
  import ConsoleIcon from './ConsoleIcon.svelte';
  import { getConnectionKind, getHostname } from '$lib/utils/source';

  interface Props {
    desktop: Desktop;
    onSelect: (processId: string) => void;
    onKill: (processId: string) => void;
    onClose: () => void;
  }

  let { desktop, onSelect, onKill, onClose }: Props = $props();

  let selectedProcessId = $state<string | null>(null);
  let confirmKillId = $state<string | null>(null);
  let cardRef: HTMLDivElement;

  let tick = $state(0);

  $effect(() => {
    const id = setInterval(() => { tick++; }, 1000);
    return () => clearInterval(id);
  });

  $effect(() => { cardRef?.focus(); });

  // When the process list changes (e.g. desktop switch), validate selection and kill confirmation
  $effect(() => {
    const ids = new Set(desktop.processes.map(p => p.id));
    if (selectedProcessId !== null && !ids.has(selectedProcessId)) {
      selectedProcessId = null;
    }
    if (confirmKillId !== null && !ids.has(confirmKillId)) {
      confirmKillId = null;
    }
  });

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
    void tick;
    const seconds = Math.floor((Date.now() - new Date(startedAt).getTime()) / 1000);
    if (seconds < 0) return '0:00';
    const h = Math.floor(seconds / 3600);
    const m = Math.floor((seconds % 3600) / 60);
    const s = seconds % 60;
    if (h > 0) return `${h}:${String(m).padStart(2, '0')}:${String(s).padStart(2, '0')}`;
    return `${m}:${String(s).padStart(2, '0')}`;
  }

  /** The console, then the desktop's own order: one that ends while the list is open does not move the others. */
  const processes = $derived([...desktop.processes.filter(isConsole), ...desktop.processes.filter((p) => !isConsole(p))]);
  const consoleOrb = (p: DesktopProcess) => (p.state === 'exited' ? 'exit' as const
    : paneTileState(processRingState(p, { executing: desktopStore.isProcessExecuting(p.id) }), 'shell').orb);

  const selectedIndex = $derived(
    selectedProcessId === null
      ? 0
      : Math.max(0, processes.findIndex(p => p.id === selectedProcessId))
  );

  function handleKeydown(event: KeyboardEvent) {
    event.stopPropagation();
    switch (event.key) {
      case 'ArrowUp': {
        event.preventDefault();
        const newIndex = (selectedIndex - 1 + processes.length) % processes.length;
        selectedProcessId = processes[newIndex]?.id ?? null;
        confirmKillId = null;
        break;
      }
      // The card has the keyboard and the arrows choose: Tab has nowhere to go but the page behind.
      case 'Tab':
        event.preventDefault();
        break;
      case 'ArrowDown': {
        event.preventDefault();
        const newIndex = (selectedIndex + 1) % processes.length;
        selectedProcessId = processes[newIndex]?.id ?? null;
        confirmKillId = null;
        break;
      }
      case 'Enter':
        event.preventDefault();
        if (processes[selectedIndex]) {
          onSelect(processes[selectedIndex].id);
          onClose();
        }
        break;
      case 'Delete': {
        event.preventDefault();
        const proc = processes[selectedIndex];
        if (proc) {
          if (confirmKillId === proc.id) {
            onKill(proc.id);
            confirmKillId = null;
          } else {
            confirmKillId = proc.id;
          }
        }
        break;
      }
      case 'Escape':
        event.preventDefault();
        onClose();
        break;
    }
  }
</script>

<div class="picker-backdrop" onclick={onClose} role="presentation">
  <div
    class="picker-card"
    onclick={(e) => e.stopPropagation()}
    onkeydown={handleKeydown}
    tabindex="-1"
    role="dialog"
    aria-modal="true"
    aria-label="Switch process"
    bind:this={cardRef}
  >
    <div class="picker-header">
      Processes &mdash; {desktop.name}
    </div>
    <div class="picker-list" role="listbox" aria-label="Processes">
      {#each processes as process, i (process.id)}
        <button
          type="button"
          role="option"
          aria-selected={i === selectedIndex}
          class="picker-item"
          class:selected={i === selectedIndex}
          class:exited={process.state === 'exited'}
          class:confirm-kill={confirmKillId === process.id}
          onclick={() => { onSelect(process.id); onClose(); }}
          tabindex="-1"
        >
          <span class="picker-indicator">
            {process.id === desktop.foregroundProcessId ? '>' : ' '}
          </span>
          {#if isConsole(process)}<ConsoleIcon state={consoleOrb(process)} connecting={consoleConnecting(process)} size="14px" />{:else}<span class="picker-state">{stateIcon(process.state)}</span>{/if}
          <span class="picker-name" title={processTitle(process)}>{processTitle(process)}</span>
          {#if isConsole(process)}
            <span class="picker-source">{consoleMachine(process)?.label}</span>
          {:else if getConnectionKind(process.sessionManagerId) !== 'local' && getHostname(process.sessionManagerId)}
            <span class="picker-source" title={getHostname(process.sessionManagerId)}>{getHostname(process.sessionManagerId)}</span>
          {/if}
          <span class="picker-duration">{formatDuration(process.startedAt)}</span>
          {#if confirmKillId === process.id}
            <span class="picker-confirm">Press Delete again to kill</span>
          {/if}
        </button>
      {/each}
    </div>
    <div class="picker-footer">
      Up/Down navigate &middot; Enter foreground &middot; Del kill &middot; Esc close
    </div>
  </div>
</div>

<style>
  .picker-backdrop {
    position: fixed;
    inset: 0;
    z-index: 100;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }

  .picker-card {
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 8px;
    width: min(600px, 92vw);
    max-height: 60vh;
    display: flex;
    flex-direction: column;
    outline: none;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }

  .picker-header {
    padding: 12px 16px;
    font-size: 14px;
    font-weight: 600;
    border-bottom: 1px solid var(--border-color);
    color: var(--text-primary);
  }

  .picker-list {
    overflow-y: auto;
    padding: 4px 0;
  }

  .picker-item {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 6px 16px;
    width: 100%;
    border: none;
    background: none;
    font: inherit;
    font-size: 13px;
    cursor: pointer;
    color: var(--text-muted);
    text-align: left;
  }

  .picker-item:hover {
    background-color: var(--bg-secondary);
  }

  .picker-item.selected {
    background-color: var(--bg-tertiary);
    color: var(--text-primary);
  }

  .picker-item.exited {
    opacity: 0.5;
  }

  .picker-item.confirm-kill {
    background-color: var(--intent-error-bg);
  }

  .picker-indicator {
    font-family: monospace;
    width: 12px;
    color: var(--text-subtle);
  }

  .picker-state {
    font-size: 8px;
    width: 12px;
    text-align: center;
  }

  .picker-name {
    font-weight: 500;
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .picker-source {
    color: var(--text-subtle);
    min-width: 0;
    max-width: 40%;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .picker-duration {
    color: var(--text-subtle);
    font-variant-numeric: tabular-nums;
  }

  .picker-confirm {
    color: var(--intent-error);
    font-size: 11px;
    font-style: italic;
  }

  .picker-footer {
    padding: 8px 16px;
    font-size: 11px;
    color: var(--text-subtle);
    border-top: 1px solid var(--border-color);
    text-align: center;
  }
</style>
