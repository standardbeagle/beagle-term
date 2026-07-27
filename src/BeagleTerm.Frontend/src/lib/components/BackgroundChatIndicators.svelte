<script lang="ts">
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';

  interface Props {
    onCountChange: (claude: number, copilot: number) => void;
  }

  let { onCountChange }: Props = $props();

  const overlayManager = getOverlayManager();

  let claudeBackgrounded = $derived(
    !!(overlayManager.activeOverlay?.claude.active && overlayManager.activeOverlay.claude.backgrounded)
  );
  let claudeLabel = $derived(
    (overlayManager.activeOverlay?.claude.init?.initialPrompt as string) || 'Claude Chat'
  );
  let claudeStatusText = $derived(overlayManager.activeOverlay?.claude.status ?? '');
  let claudeLastResponseText = $derived(overlayManager.activeOverlay?.claude.lastResponse ?? '');

  let copilotBackgrounded = $derived(
    !!(overlayManager.activeOverlay?.copilot.active && overlayManager.activeOverlay.copilot.backgrounded)
  );
  let copilotLabel = $derived(
    (overlayManager.activeOverlay?.copilot.init?.initialPrompt as string) || 'Copilot'
  );
  let copilotStatusText = $derived(overlayManager.activeOverlay?.copilot.status ?? '');
  let copilotLastResponseText = $derived(overlayManager.activeOverlay?.copilot.lastResponse ?? '');

  $effect(() => {
    onCountChange(claudeBackgrounded ? 1 : 0, copilotBackgrounded ? 1 : 0);
  });

  export function closeAll(): void {
    if (claudeBackgrounded) {
      overlayManager.activeOverlay?.claude.close();
    }
    if (copilotBackgrounded) {
      overlayManager.activeOverlay?.copilot.close();
    }
  }
</script>

{#if claudeBackgrounded}
  <div class="section-header">
    <span class="section-title">Claude Sessions</span>
    <span class="section-count">1</span>
  </div>

  {@const isActive = claudeStatusText === 'Thinking...' || claudeStatusText.startsWith('Using ') || claudeStatusText === 'Responding...'}

  <article class="process-card claude-card" class:running={isActive} class:backgrounded={!isActive}>
    <div class="card-header">
      <div class="status-indicator">
        {#if isActive}
          <span class="spinner claude-spinner"></span>
        {:else}
          <span class="icon backgrounded-icon">&#x23F8;</span>
        {/if}
      </div>

      <div class="card-info">
        <code class="command">{claudeLabel.length > 40 ? claudeLabel.slice(0, 40) + '...' : claudeLabel}</code>
        <div class="meta">
          <span class="claude-badge">Claude</span>
          <span class="claude-status-text" class:active={isActive}>{claudeStatusText}</span>
        </div>
      </div>

      <button
        type="button"
        class="close-btn"
        style="opacity: 1;"
        onclick={() => overlayManager.activeOverlay?.claude.close()}
        title="Close Claude session"
      >
        &times;
      </button>
    </div>

    <div class="card-body">
      <div class="output-toolbar">
        <button
          type="button"
          class="toolbar-btn foreground-btn claude-foreground-btn"
          onclick={() => overlayManager.activeOverlay?.claude.foreground()}
          title="Bring to foreground"
        >
          &#x25B6; Foreground
        </button>
        <button
          type="button"
          class="toolbar-btn danger"
          onclick={() => overlayManager.activeOverlay?.claude.close()}
          title="Close Claude session"
        >
          &times; Close
        </button>
      </div>

      {#if claudeLastResponseText}
        <div class="output-content claude-preview">
          <div class="claude-last-response">{claudeLastResponseText.length > 200 ? claudeLastResponseText.slice(0, 200) + '...' : claudeLastResponseText}</div>
        </div>
      {/if}
    </div>
  </article>
{/if}

{#if copilotBackgrounded}
  <div class="section-header">
    <span class="section-title">Copilot Sessions</span>
    <span class="section-count">1</span>
  </div>

  {@const isCopilotActive = copilotStatusText === 'Thinking...' || copilotStatusText === 'Responding...' || copilotStatusText.startsWith('Running ')}

  <article class="process-card copilot-card" class:running={isCopilotActive} class:backgrounded={!isCopilotActive}>
    <div class="card-header">
      <div class="status-indicator">
        {#if isCopilotActive}
          <span class="spinner copilot-spinner"></span>
        {:else}
          <span class="icon backgrounded-icon">&#x23F8;</span>
        {/if}
      </div>

      <div class="card-info">
        <code class="command">{copilotLabel.length > 40 ? copilotLabel.slice(0, 40) + '...' : copilotLabel}</code>
        <div class="meta">
          <span class="copilot-badge">Copilot</span>
          <span class="copilot-status-text" class:active={isCopilotActive}>{copilotStatusText}</span>
        </div>
      </div>

      <button
        type="button"
        class="close-btn"
        style="opacity: 1;"
        onclick={() => overlayManager.activeOverlay?.copilot.close()}
        title="Close Copilot session"
      >
        &times;
      </button>
    </div>

    <div class="card-body">
      <div class="output-toolbar">
        <button
          type="button"
          class="toolbar-btn foreground-btn copilot-foreground-btn"
          onclick={() => overlayManager.activeOverlay?.copilot.foreground()}
          title="Bring to foreground"
        >
          &#x25B6; Foreground
        </button>
        <button
          type="button"
          class="toolbar-btn danger"
          onclick={() => overlayManager.activeOverlay?.copilot.close()}
          title="Close Copilot session"
        >
          &times; Close
        </button>
      </div>

      {#if copilotLastResponseText}
        <div class="output-content copilot-preview">
          <div class="copilot-last-response">{copilotLastResponseText.length > 200 ? copilotLastResponseText.slice(0, 200) + '...' : copilotLastResponseText}</div>
        </div>
      {/if}
    </div>
  </article>
{/if}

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

  .claude-card {
    border-left-color: var(--category-accent);
  }

  .claude-card.backgrounded {
    border-left-color: var(--intent-warning);
  }

  .claude-badge {
    background-color: var(--category-accent);
    color: white;
    padding: 0 4px;
    border-radius: 3px;
    font-size: 0.85em;
  }

  .claude-foreground-btn {
    background-color: var(--category-accent);
    border-color: var(--category-accent);
  }

  .claude-foreground-btn:hover {
    background-color: color-mix(in srgb, var(--category-accent) 85%, white);
    border-color: color-mix(in srgb, var(--category-accent) 85%, white);
    color: white;
  }

  .claude-spinner {
    border-top-color: var(--category-accent);
  }

  .claude-status-text {
    color: var(--fg-muted);
    font-size: 0.9em;
  }

  .claude-status-text.active {
    color: var(--category-accent);
  }

  .claude-preview {
    font-size: 0.85em;
    max-height: 120px;
  }

  .claude-last-response {
    color: var(--fg-secondary);
    white-space: pre-wrap;
    word-break: break-word;
    line-height: 1.4;
  }

  .copilot-card {
    border-left-color: var(--accent-cyan);
  }

  .copilot-card.backgrounded {
    border-left-color: var(--intent-warning);
  }

  .copilot-badge {
    background-color: var(--accent-cyan);
    color: white;
    padding: 0 4px;
    border-radius: 3px;
    font-size: 0.85em;
  }

  .copilot-foreground-btn {
    background-color: var(--accent-cyan);
    border-color: var(--accent-cyan);
  }

  .copilot-foreground-btn:hover {
    background-color: color-mix(in srgb, var(--accent-cyan) 85%, white);
    border-color: color-mix(in srgb, var(--accent-cyan) 85%, white);
    color: white;
  }

  .copilot-spinner {
    border-top-color: var(--accent-cyan);
  }

  .copilot-status-text {
    color: var(--fg-muted);
    font-size: 0.9em;
  }

  .copilot-status-text.active {
    color: var(--accent-cyan);
  }

  .copilot-preview {
    font-size: 0.85em;
    max-height: 120px;
  }

  .copilot-last-response {
    color: var(--fg-secondary);
    white-space: pre-wrap;
    word-break: break-word;
    line-height: 1.4;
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

  .spinner {
    width: 14px;
    height: 14px;
    border: 2px solid var(--fg-muted);
    border-top-color: var(--accent-blue);
    border-radius: 50%;
    animation: spin 1s linear infinite;
  }

  @keyframes spin {
    to {
      transform: rotate(360deg);
    }
  }

  .icon {
    font-size: 0.95em;
  }

  .backgrounded-icon {
    color: var(--intent-warning);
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
    color: white;
  }

  .foreground-btn:hover {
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
</style>
