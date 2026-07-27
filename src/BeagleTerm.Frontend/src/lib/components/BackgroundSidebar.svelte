<script lang="ts">
  import BackgroundNotifications from './BackgroundNotifications.svelte';
  import BackgroundProcessList from './BackgroundProcessList.svelte';
  import BackgroundJobList from './BackgroundJobList.svelte';
  import BackgroundPtyList from './BackgroundPtyList.svelte';
  import BackgroundChatIndicators from './BackgroundChatIndicators.svelte';

  let { visible = true }: { visible?: boolean } = $props();

  let processListRef: ReturnType<typeof BackgroundProcessList> | undefined;
  let jobListRef: ReturnType<typeof BackgroundJobList> | undefined;
  let ptyListRef: ReturnType<typeof BackgroundPtyList> | undefined;
  let chatRef: ReturnType<typeof BackgroundChatIndicators> | undefined;

  let expandedSection = $state<string | null>(null);

  let processRunning = $state(0);
  let processTotal = $state(0);
  let jobRunning = $state(0);
  let jobTotal = $state(0);
  let ptyRunning = $state(0);
  let ptyTotal = $state(0);
  let claudeCount = $state(0);
  let copilotCount = $state(0);

  let totalRunning = $derived(processRunning + jobRunning + ptyRunning + claudeCount + copilotCount);
  let hasAnyItems = $derived(processTotal > 0 || jobTotal > 0 || ptyTotal > 0 || claudeCount > 0 || copilotCount > 0);

  function handleExpandSection(section: string | null) {
    expandedSection = section;
  }

  function stopAll() {
    processListRef?.killAll();
    jobListRef?.stopAll();
    ptyListRef?.closeAll();
  }

  function clearAll() {
    processListRef?.clearAll();
    jobListRef?.clearAll();
    ptyListRef?.closeAll();
    chatRef?.closeAll();
  }
</script>

<aside class="sidebar" class:hidden={!visible}>
  <header class="sidebar-header">
    <div class="header-left">
      <span class="title">Background Tasks</span>
      <span class="badge">{totalRunning} running</span>
    </div>
    {#if hasAnyItems}
      <div class="header-actions">
        {#if processRunning > 0 || jobRunning > 0 || ptyRunning > 0}
          <button type="button" class="header-btn" onclick={stopAll} title="Stop all running">
            &#x25A0; Stop All
          </button>
        {/if}
        <button type="button" class="header-btn danger" onclick={clearAll} title="Clear all">
          &times; Clear All
        </button>
      </div>
    {/if}
  </header>

  <div class="process-cards">
    <BackgroundNotifications />

    <BackgroundProcessList
      bind:this={processListRef}
      {expandedSection}
      onExpandSection={handleExpandSection}
      onCountChange={(r, t) => { processRunning = r; processTotal = t; }}
    />

    <BackgroundJobList
      bind:this={jobListRef}
      {expandedSection}
      onExpandSection={handleExpandSection}
      onCountChange={(r, t) => { jobRunning = r; jobTotal = t; }}
    />

    <BackgroundPtyList
      bind:this={ptyListRef}
      {expandedSection}
      onExpandSection={handleExpandSection}
      onCountChange={(r, t) => { ptyRunning = r; ptyTotal = t; }}
    />

    <BackgroundChatIndicators
      bind:this={chatRef}
      onCountChange={(c, p) => { claudeCount = c; copilotCount = p; }}
    />

    {#if !hasAnyItems}
      <div class="empty-state">
        <div class="empty-icon">&#x2699;</div>
        <p>No background tasks</p>
        <p class="hint">Click "Background" while a command is running, use Start-Job in PowerShell, or run /x to start a PTY session</p>
      </div>
    {/if}
  </div>
</aside>

<style>
  .sidebar {
    display: flex;
    flex-direction: column;
    width: 350px;
    min-width: 280px;
    max-width: 500px;
    background-color: var(--bg-secondary);
    border-left: 1px solid var(--border-color);
    font-size: var(--font-size);
  }

  .sidebar.hidden {
    display: none;
  }

  .sidebar-header {
    display: flex;
    justify-content: space-between;
    align-items: center;
    gap: var(--spacing-sm);
    padding: var(--spacing-sm) var(--spacing-md);
    border-bottom: 1px solid var(--border-color);
    background-color: var(--bg-tertiary);
    flex-wrap: wrap;
  }

  .header-left { display: flex; align-items: center; gap: var(--spacing-sm); }
  .header-actions { display: flex; gap: var(--spacing-xs); }

  .header-btn {
    padding: 2px 8px;
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    font-size: 0.75em;
    cursor: pointer;
    transition: all 0.1s;
  }

  .header-btn:hover {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
  }

  .header-btn.danger:hover {
    border-color: var(--accent-red);
    color: var(--accent-red);
  }

  .title { font-weight: 600; color: var(--fg-primary); }
  .badge { font-size: 0.8em; padding: 2px 8px; background-color: var(--bg-primary); border-radius: 10px; color: var(--fg-muted); }

  .process-cards {
    flex: 1;
    overflow-y: auto;
    padding: var(--spacing-sm);
    display: flex;
    flex-direction: column;
    gap: var(--spacing-sm);
  }

  .empty-state {
    display: flex;
    flex-direction: column;
    align-items: center;
    justify-content: center;
    padding: var(--spacing-lg);
    color: var(--fg-muted);
    text-align: center;
  }

  .empty-icon { font-size: 2em; margin-bottom: var(--spacing-sm); opacity: 0.5; }
  .empty-state p { margin: 0; }
  .hint { font-size: 0.85em; margin-top: var(--spacing-xs) !important; opacity: 0.7; }
</style>
