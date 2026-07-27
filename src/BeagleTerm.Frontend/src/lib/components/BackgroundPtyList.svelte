<script lang="ts">
  import { desktopStore } from '$lib/stores/desktop.svelte';

  function autofocusAction(node: HTMLElement) {
    node.focus();
  }

  interface Props {
    expandedSection: string | null;
    onExpandSection: (section: string | null) => void;
    onCountChange: (running: number, total: number) => void;
  }

  let { expandedSection, onExpandSection, onCountChange }: Props = $props();

  let ptySessions = $derived(
    desktopStore.activeDesktop?.processes.filter(p => p.type === 'pty') ?? []
  );

  let expandedPtySessionId = $state<string | null>(null);
  let renamingSessionId = $state<string | null>(null);
  let renameInputValue = $state('');

  let runningCount = $derived(ptySessions.filter((p) => p.state === 'running').length);

  $effect(() => {
    onCountChange(runningCount, ptySessions.length);
  });

  // Clear stale state when the active desktop changes
  $effect(() => {
    desktopStore.activeDesktopId;
    expandedPtySessionId = null;
    renamingSessionId = null;
  });

  // Collapse when another section takes focus
  $effect(() => {
    if (expandedSection !== null && expandedSection !== 'pty') {
      expandedPtySessionId = null;
    }
  });

  function toggleExpand(processId: string) {
    if (expandedPtySessionId === processId) {
      expandedPtySessionId = null;
      onExpandSection(null);
    } else {
      expandedPtySessionId = processId;
      onExpandSection('pty');
    }
  }

  function foregroundSession(sessionId: string) {
    desktopStore.foregroundPtySession(sessionId);
    expandedPtySessionId = null;
  }

  function detachSession(e: MouseEvent, sessionId: string) {
    e.stopPropagation();
    desktopStore.detachPtySession(sessionId);
  }

  function reattachSession(sessionId: string) {
    desktopStore.reattachPtySession(sessionId);
    expandedPtySessionId = null;
  }

  function closeSession(e: MouseEvent, sessionId: string) {
    e.stopPropagation();
    desktopStore.closePtySession(sessionId);
    if (expandedPtySessionId === sessionId) {
      expandedPtySessionId = null;
    }
    if (renamingSessionId === sessionId) {
      renamingSessionId = null;
    }
  }

  function startRename(processId: string, currentName: string) {
    renamingSessionId = processId;
    renameInputValue = currentName;
  }

  function commitRename(sessionId: string) {
    const trimmed = renameInputValue.trim();
    if (trimmed && trimmed !== '') {
      desktopStore.renamePtySession(sessionId, trimmed);
    }
    renamingSessionId = null;
  }

  function cancelRename() {
    renamingSessionId = null;
  }

  function handleRenameKeydown(e: KeyboardEvent, sessionId: string) {
    if (e.key === 'Enter') {
      e.preventDefault();
      commitRename(sessionId);
    } else if (e.key === 'Escape') {
      e.preventDefault();
      cancelRename();
    }
  }

  export function closeAll() {
    ptySessions.forEach((p) => { if (p.sessionId) desktopStore.closePtySession(p.sessionId); });
    expandedPtySessionId = null;
    renamingSessionId = null;
  }

  export function resetExpanded() {
    expandedPtySessionId = null;
    renamingSessionId = null;
  }
</script>

{#if ptySessions.length > 0}
  <div class="section-header">
    <span class="section-title">Sessions</span>
    <span class="section-count">{ptySessions.length}</span>
  </div>
{/if}

{#each ptySessions as ptySession (ptySession.id)}
  {@const isExpanded = expandedPtySessionId === ptySession.id}
  {@const isActive = ptySession.sessionId === desktopStore.activePtySessionId}
  {@const isRenaming = renamingSessionId === ptySession.id}
  {@const sessionState = ptySession.state}
  {@const source = ptySession.source}

  <article
    class="process-card pty-card"
    class:expanded={isExpanded}
    class:running={sessionState === 'running'}
    class:detached={sessionState === 'detached'}
    class:exited={sessionState === 'exited'}
    class:active={isActive}
  >
    <div
      class="card-header"
      role="button"
      tabindex="0"
      onclick={() => toggleExpand(ptySession.id)}
      onkeydown={(e) => e.key === 'Enter' && toggleExpand(ptySession.id)}
    >
      <div class="status-indicator">
        {#if sessionState === 'running'}
          {#if isActive}
            <span class="session-dot dot-running"></span>
          {:else}
            <span class="session-dot dot-running"></span>
          {/if}
        {:else if sessionState === 'detached'}
          <span class="session-dot dot-detached"></span>
        {:else}
          <span class="session-dot dot-exited"></span>
        {/if}
      </div>

      <div class="card-info">
        {#if isRenaming}
          <input
            class="rename-input"
            type="text"
            bind:value={renameInputValue}
            onkeydown={(e) => handleRenameKeydown(e, ptySession.sessionId ?? '')}
            onblur={() => { if (ptySession.sessionId) commitRename(ptySession.sessionId); }}
            onclick={(e) => e.stopPropagation()}
            use:autofocusAction
          />
        {:else}
          <code
            class="command session-name"
            ondblclick={(e) => { e.stopPropagation(); startRename(ptySession.id, ptySession.name); }}
            title="Double-click to rename"
          >{ptySession.name}</code>
        {/if}
        <div class="meta">
          {#if source?.kind === 'ssh'}
            <span class="host-badge transport-ssh" title={source.hostname}>SSH</span>
          {:else if source?.kind === 'docker'}
            <span class="host-badge transport-docker" title={source.hostname}>Docker</span>
          {:else if source?.kind === 'wsl'}
            <span class="host-badge transport-wsl" title={source.hostname}>WSL</span>
          {:else if source?.hostname}
            <span class="host-badge">{source.hostname}</span>
          {/if}
          <span class="session-state-text" class:state-running={sessionState === 'running'} class:state-detached={sessionState === 'detached'} class:state-exited={sessionState === 'exited'}>
            {#if sessionState === 'running' && isActive}
              Active
            {:else if sessionState === 'running'}
              Running
            {:else if sessionState === 'detached'}
              Detached
            {:else}
              Exited
            {/if}
          </span>
        </div>
      </div>

      <div class="expand-icon">{isExpanded ? '\u25BC' : '\u25B6'}</div>

      <button
        type="button"
        class="close-btn"
        onclick={(e) => { if (ptySession.sessionId) closeSession(e, ptySession.sessionId); }}
        title="Close session"
      >
        &times;
      </button>
    </div>

    {#if isExpanded}
      <div class="card-body">
        <div class="output-toolbar">
          {#if sessionState === 'running'}
            {#if !isActive}
              <button
                type="button"
                class="toolbar-btn foreground-btn"
                onclick={() => { if (ptySession.sessionId) foregroundSession(ptySession.sessionId); }}
                title="Bring to foreground"
              >
                &#x25B6; Foreground
              </button>
            {/if}
            <button
              type="button"
              class="toolbar-btn detach-btn"
              onclick={(e) => { if (ptySession.sessionId) detachSession(e, ptySession.sessionId); }}
              title="Detach session (process stays alive)"
            >
              &#x23CF; Detach
            </button>
            <button
              type="button"
              class="toolbar-btn danger"
              onclick={(e) => { if (ptySession.sessionId) closeSession(e, ptySession.sessionId); }}
              title="Close session"
            >
              &times; Close
            </button>
          {:else if sessionState === 'detached'}
            <button
              type="button"
              class="toolbar-btn foreground-btn"
              onclick={() => { if (ptySession.sessionId) reattachSession(ptySession.sessionId); }}
              title="Reattach to session"
            >
              &#x25B6; Reattach
            </button>
            <button
              type="button"
              class="toolbar-btn danger"
              onclick={(e) => { if (ptySession.sessionId) closeSession(e, ptySession.sessionId); }}
              title="Close session"
            >
              &times; Close
            </button>
          {:else}
            <button
              type="button"
              class="toolbar-btn danger"
              onclick={(e) => { if (ptySession.sessionId) closeSession(e, ptySession.sessionId); }}
              title="Remove session"
            >
              &times; Close
            </button>
          {/if}
        </div>

        <div class="output-content pty-info">
          <div class="pty-info-row">
            <span class="pty-info-label">Command:</span>
            <code class="pty-info-value">{ptySession.command}</code>
          </div>
          <div class="pty-info-row">
            <span class="pty-info-label">Host:</span>
            <code class="pty-info-value">{source?.hostname ?? 'local'}</code>
          </div>
          {#if ptySession.pid && ptySession.pid > 0}
            <div class="pty-info-row">
              <span class="pty-info-label">PID:</span>
              <code class="pty-info-value">{ptySession.pid}</code>
            </div>
          {/if}
          <div class="pty-info-row">
            <span class="pty-info-label">Status:</span>
            <span class="pty-info-value pty-status-value" class:running={sessionState === 'running'} class:backgrounded={sessionState === 'detached'}>
              {#if sessionState === 'running' && isActive}
                Active (in foreground)
              {:else if sessionState === 'running'}
                Running (backgrounded)
              {:else if sessionState === 'detached'}
                Detached
              {:else}
                Exited (code {ptySession.exitCode ?? 'unknown'})
              {/if}
            </span>
          </div>
        </div>
      </div>
    {/if}
  </article>
{/each}

<style>
  .section-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: var(--spacing-xs) var(--spacing-sm);
    margin-top: var(--spacing-sm);
    color: var(--fg-muted);
    font-size: 0.75em;
    text-transform: uppercase;
    letter-spacing: 0.5px;
  }

  .section-header:first-child {
    margin-top: 0;
  }

  .section-title {
    font-weight: 600;
  }

  .section-count {
    background-color: var(--bg-tertiary);
    padding: 1px 6px;
    border-radius: 8px;
  }

  .process-card {
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 6px;
    overflow: hidden;
    transition: border-color 0.15s;
  }

  .process-card:hover {
    border-color: var(--fg-muted);
  }

  .process-card.running {
    border-left: 3px solid var(--accent-blue);
  }

  .process-card.expanded {
    border-color: var(--accent-blue);
  }

  .pty-card {
    border-left-color: var(--accent-cyan);
  }

  .pty-card.running {
    border-left-color: var(--intent-success);
  }

  .pty-card.detached {
    border-left-color: var(--intent-warning);
  }

  .pty-card.exited {
    border-left-color: var(--text-subtle);
  }

  .pty-card.active {
    border-left-color: var(--intent-success);
  }

  .session-dot {
    display: inline-block;
    width: 10px;
    height: 10px;
    border-radius: 50%;
  }

  .dot-running {
    background-color: var(--intent-success);
    box-shadow: 0 0 4px var(--intent-success);
  }

  .dot-detached {
    background-color: var(--intent-warning);
  }

  .dot-exited {
    background-color: var(--text-subtle);
  }

  .session-name {
    cursor: default;
  }

  .rename-input {
    width: 100%;
    padding: 2px 4px;
    font-family: var(--font-mono);
    font-size: 0.9em;
    background-color: var(--bg-secondary);
    border: 1px solid var(--accent-blue);
    border-radius: 3px;
    color: var(--fg-primary);
    outline: none;
  }

  .rename-input:focus {
    border-color: var(--accent-cyan);
  }

  .host-badge {
    background-color: var(--bg-tertiary);
    color: var(--fg-muted);
    padding: 0 4px;
    border-radius: 3px;
    font-size: 0.85em;
    font-weight: 500;
  }

  .host-badge.transport-ssh {
    background-color: color-mix(in srgb, var(--intent-success) 20%, var(--bg-tertiary));
    color: var(--intent-success);
  }

  .host-badge.transport-docker {
    background-color: color-mix(in srgb, var(--intent-info) 20%, var(--bg-tertiary));
    color: var(--intent-info);
  }

  .host-badge.transport-wsl {
    background-color: color-mix(in srgb, var(--obj-process) 20%, var(--bg-tertiary));
    color: var(--obj-process);
  }

  .session-state-text {
    color: var(--fg-secondary);
    font-size: 0.9em;
  }

  .session-state-text.state-running {
    color: var(--intent-success);
  }

  .session-state-text.state-detached {
    color: var(--intent-warning);
  }

  .session-state-text.state-exited {
    color: var(--fg-muted);
  }

  .detach-btn {
    color: var(--intent-warning);
    border-color: var(--intent-warning);
  }

  .detach-btn:hover {
    background-color: color-mix(in srgb, var(--intent-warning) 15%, transparent);
    color: var(--intent-warning);
  }

  .card-header {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    width: 100%;
    padding: var(--spacing-sm) var(--spacing-md);
    background: transparent;
    border: none;
    text-align: left;
    cursor: pointer;
    color: var(--fg-primary);
    transition: background-color 0.1s;
  }

  .card-header:hover {
    background-color: var(--bg-hover);
  }

  .status-indicator {
    width: 20px;
    display: flex;
    justify-content: center;
    flex-shrink: 0;
  }

  .card-info {
    flex: 1;
    min-width: 0;
  }

  .command {
    display: block;
    font-family: var(--font-mono);
    font-size: 0.9em;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    color: var(--fg-primary);
  }

  .meta {
    display: flex;
    gap: var(--spacing-sm);
    margin-top: 2px;
    color: var(--fg-muted);
    font-size: 0.8em;
  }

  .expand-icon {
    color: var(--fg-muted);
    font-size: 0.75em;
    transition: transform 0.15s;
  }

  .close-btn {
    padding: 0 6px;
    background: transparent;
    border: none;
    color: var(--fg-muted);
    font-size: 1.1em;
    cursor: pointer;
    opacity: 0;
    transition: all 0.1s;
    line-height: 1;
  }

  .card-header:hover .close-btn {
    opacity: 1;
  }

  .close-btn:hover {
    color: var(--accent-red);
  }

  .card-body {
    border-top: 1px solid var(--border-color);
  }

  .output-toolbar {
    display: flex;
    justify-content: flex-end;
    gap: var(--spacing-xs);
    padding: var(--spacing-xs) var(--spacing-sm);
    background-color: var(--bg-tertiary);
    border-bottom: 1px solid var(--border-color);
  }

  .toolbar-btn {
    padding: 3px 8px;
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    font-size: 0.8em;
    cursor: pointer;
    transition: all 0.1s;
  }

  .toolbar-btn:hover {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
  }

  .toolbar-btn.danger:hover {
    border-color: var(--accent-red);
    color: var(--accent-red);
  }

  .foreground-btn {
    background-color: var(--accent-cyan);
    border-color: var(--accent-cyan);
    color: white;
  }

  .foreground-btn:hover {
    background-color: color-mix(in srgb, var(--accent-cyan) 85%, white);
    border-color: color-mix(in srgb, var(--accent-cyan) 85%, white);
    color: white;
  }

  .output-content {
    max-height: 300px;
    overflow-y: auto;
    padding: var(--spacing-sm);
    font-family: var(--font-mono);
    font-size: 0.85em;
    background-color: var(--bg-secondary);
  }

  .pty-info {
    padding: var(--spacing-sm);
  }

  .pty-info-row {
    display: flex;
    gap: var(--spacing-sm);
    padding: 4px 0;
    border-bottom: 1px solid var(--border-color);
  }

  .pty-info-row:last-child {
    border-bottom: none;
  }

  .pty-info-label {
    min-width: 80px;
    color: var(--fg-muted);
    flex-shrink: 0;
  }

  .pty-info-value {
    color: var(--fg-primary);
    word-break: break-all;
  }

  .pty-status-value.running {
    color: var(--intent-success);
  }

  .pty-status-value.backgrounded {
    color: var(--intent-warning);
  }
</style>
