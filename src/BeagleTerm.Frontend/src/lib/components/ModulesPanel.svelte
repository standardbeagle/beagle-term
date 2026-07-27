<script lang="ts">
  import { onMount } from 'svelte';
  import { send, on } from '$lib/stores/messages';
  import type {
    PSModule,
    ModulesListPayload,
    ModuleImportResultPayload,
    ModuleInstallResultPayload,
    ModuleUpdateResultPayload,
    ModuleRemoveResultPayload,
    ModuleSearchResultPayload,
    PSModuleGalleryResult
  } from '$lib/types';

  interface Props {
    onClose: () => void;
  }

  let { onClose }: Props = $props();

  // State
  let modules = $state<PSModule[]>([]);
  let loading = $state(true);
  let filter = $state('');
  let expandedModule = $state<string | null>(null);
  let activeTab = $state<'installed' | 'gallery'>('installed');

  // Gallery search state
  let galleryQuery = $state('');
  let galleryResults = $state<PSModuleGalleryResult[]>([]);
  let galleryLoading = $state(false);

  // Operation status
  let operationStatus = $state<{ type: 'success' | 'error'; message: string } | null>(null);

  // Derived filtered modules
  const filteredModules = $derived(
    filter
      ? modules.filter(
          (m) =>
            m.name.toLowerCase().includes(filter.toLowerCase()) ||
            m.description?.toLowerCase().includes(filter.toLowerCase()) ||
            m.author?.toLowerCase().includes(filter.toLowerCase())
        )
      : modules
  );

  // Group modules by loaded status
  const loadedModules = $derived(filteredModules.filter((m) => m.isLoaded));
  const availableModules = $derived(filteredModules.filter((m) => !m.isLoaded));

  onMount(() => {
    const unsubList = on<ModulesListPayload>('modules:list:result', (payload) => {
      modules = payload.modules.sort((a, b) =>
        a.name.localeCompare(b.name, undefined, { sensitivity: 'base' })
      );
      loading = false;
      if (payload.error) {
        showStatus('error', `Failed to load modules: ${payload.error}`);
      }
    });

    const unsubImport = on<ModuleImportResultPayload>('modules:import:result', (payload) => {
      if (payload.success) {
        showStatus('success', `Module "${payload.name}" imported successfully`);
        // Refresh module list
        send('modules:list', {});
      } else {
        showStatus('error', `Failed to import "${payload.name}": ${payload.error}`);
      }
    });

    const unsubInstall = on<ModuleInstallResultPayload>('modules:install:result', (payload) => {
      if (payload.success) {
        showStatus('success', `Module "${payload.name}" v${payload.installedVersion} installed`);
        send('modules:list', {});
      } else {
        showStatus('error', `Failed to install "${payload.name}": ${payload.error}`);
      }
    });

    const unsubUpdate = on<ModuleUpdateResultPayload>('modules:update:result', (payload) => {
      if (payload.success) {
        showStatus('success', `Module "${payload.name}" updated to v${payload.newVersion}`);
        send('modules:list', {});
      } else {
        showStatus('error', `Failed to update "${payload.name}": ${payload.error}`);
      }
    });

    const unsubRemove = on<ModuleRemoveResultPayload>('modules:remove:result', (payload) => {
      if (payload.success) {
        showStatus('success', `Module "${payload.name}" removed`);
        send('modules:list', {});
      } else {
        showStatus('error', `Failed to remove "${payload.name}": ${payload.error}`);
      }
    });

    const unsubSearch = on<ModuleSearchResultPayload>('modules:search:result', (payload) => {
      galleryResults = payload.results;
      galleryLoading = false;
      if (payload.error) {
        showStatus('error', `Gallery search failed: ${payload.error}`);
      }
    });

    // Request initial list
    send('modules:list', {});

    return () => {
      unsubList();
      unsubImport();
      unsubInstall();
      unsubUpdate();
      unsubRemove();
      unsubSearch();
    };
  });

  function showStatus(type: 'success' | 'error', message: string) {
    operationStatus = { type, message };
    setTimeout(() => {
      operationStatus = null;
    }, 4000);
  }

  function toggleExpand(name: string) {
    expandedModule = expandedModule === name ? null : name;
  }

  function importModule(name: string) {
    send('modules:import', { name });
  }

  function updateModule(name: string) {
    send('modules:update', { name });
  }

  function removeModule(name: string) {
    if (confirm(`Remove module "${name}"? This will uninstall it from your system.`)) {
      send('modules:remove', { name });
    }
  }

  function searchGallery() {
    if (galleryQuery.trim()) {
      galleryLoading = true;
      send('modules:search', { query: galleryQuery.trim() });
    }
  }

  function installFromGallery(name: string) {
    send('modules:install', { name, scope: 'CurrentUser' });
  }

  function handleKeydown(event: KeyboardEvent) {
    if (event.key === 'Escape') {
      onClose();
    }
  }
</script>

<svelte:window onkeydown={handleKeydown} />

<div class="modules-panel">
  <div class="panel-header">
    <h2>PowerShell Modules</h2>
    <button type="button" class="close-btn" onclick={onClose} title="Close (Esc)">×</button>
  </div>

  {#if operationStatus}
    <div class="status-toast" class:success={operationStatus.type === 'success'} class:error={operationStatus.type === 'error'}>
      {operationStatus.message}
    </div>
  {/if}

  <div class="tabs">
    <button
      type="button"
      class="tab"
      class:active={activeTab === 'installed'}
      onclick={() => (activeTab = 'installed')}
    >
      Installed ({modules.length})
    </button>
    <button
      type="button"
      class="tab"
      class:active={activeTab === 'gallery'}
      onclick={() => (activeTab = 'gallery')}
    >
      Gallery
    </button>
  </div>

  {#if activeTab === 'installed'}
    <div class="filter-bar">
      <input
        type="text"
        placeholder="Filter modules..."
        bind:value={filter}
        class="filter-input"
      />
      <button type="button" class="refresh-btn" onclick={() => send('modules:list', {})} title="Refresh">
        ↻
      </button>
    </div>

    <div class="modules-list">
      {#if loading}
        <div class="loading">Loading modules...</div>
      {:else if filteredModules.length === 0}
        <div class="empty">
          {filter ? 'No modules match your filter' : 'No modules installed'}
        </div>
      {:else}
        {#if loadedModules.length > 0}
          <div class="section">
            <div class="section-header">Loaded ({loadedModules.length})</div>
            {#each loadedModules as mod (mod.name)}
              <div class="module-card" class:expanded={expandedModule === mod.name}>
                <button type="button" class="module-main" onclick={() => toggleExpand(mod.name)}>
                  <div class="module-info">
                    <span class="module-name">{mod.name}</span>
                    <span class="module-version">v{mod.version}</span>
                    <span class="module-badge loaded">Loaded</span>
                  </div>
                  <div class="module-author">{mod.author || 'Unknown author'}</div>
                </button>
                {#if expandedModule === mod.name}
                  <div class="module-details">
                    <p class="module-desc">{mod.description || 'No description available'}</p>
                    <div class="module-meta">
                      <span class="meta-item">Type: {mod.moduleType}</span>
                      <span class="meta-item">Commands: {mod.exportedCommands?.length ?? 0}</span>
                    </div>
                    {#if mod.exportedCommands && mod.exportedCommands.length > 0}
                      <div class="commands-list">
                        <strong>Commands:</strong>
                        <div class="commands">
                          {#each mod.exportedCommands.slice(0, 10) as cmd}
                            <span class="command-tag">{cmd}</span>
                          {/each}
                          {#if mod.exportedCommands.length > 10}
                            <span class="command-more">+{mod.exportedCommands.length - 10} more</span>
                          {/if}
                        </div>
                      </div>
                    {/if}
                    <div class="module-actions">
                      <button type="button" class="action-btn" onclick={() => updateModule(mod.name)}>
                        Update
                      </button>
                    </div>
                  </div>
                {/if}
              </div>
            {/each}
          </div>
        {/if}

        {#if availableModules.length > 0}
          <div class="section">
            <div class="section-header">Available ({availableModules.length})</div>
            {#each availableModules as mod (mod.name)}
              <div class="module-card" class:expanded={expandedModule === mod.name}>
                <button type="button" class="module-main" onclick={() => toggleExpand(mod.name)}>
                  <div class="module-info">
                    <span class="module-name">{mod.name}</span>
                    <span class="module-version">v{mod.version}</span>
                  </div>
                  <div class="module-author">{mod.author || 'Unknown author'}</div>
                </button>
                {#if expandedModule === mod.name}
                  <div class="module-details">
                    <p class="module-desc">{mod.description || 'No description available'}</p>
                    <div class="module-meta">
                      <span class="meta-item">Type: {mod.moduleType}</span>
                      <span class="meta-item">Commands: {mod.exportedCommands?.length ?? 0}</span>
                    </div>
                    <div class="module-actions">
                      <button type="button" class="action-btn primary" onclick={() => importModule(mod.name)}>
                        Import
                      </button>
                      <button type="button" class="action-btn" onclick={() => updateModule(mod.name)}>
                        Update
                      </button>
                      <button type="button" class="action-btn danger" onclick={() => removeModule(mod.name)}>
                        Remove
                      </button>
                    </div>
                  </div>
                {/if}
              </div>
            {/each}
          </div>
        {/if}
      {/if}
    </div>
  {:else}
    <!-- Gallery Tab -->
    <div class="gallery-search">
      <input
        type="text"
        placeholder="Search PowerShell Gallery..."
        bind:value={galleryQuery}
        class="filter-input"
        onkeydown={(e) => e.key === 'Enter' && searchGallery()}
      />
      <button type="button" class="search-btn" onclick={searchGallery} disabled={galleryLoading}>
        {galleryLoading ? '...' : 'Search'}
      </button>
    </div>

    <div class="modules-list">
      {#if galleryLoading}
        <div class="loading">Searching PowerShell Gallery...</div>
      {:else if galleryResults.length === 0}
        <div class="empty">
          {galleryQuery ? 'No modules found' : 'Search the PowerShell Gallery to find and install modules'}
        </div>
      {:else}
        {#each galleryResults as result (result.name)}
          <div class="module-card gallery-card">
            <div class="module-main">
              <div class="module-info">
                <span class="module-name">{result.name}</span>
                <span class="module-version">v{result.version}</span>
                {#if result.isInstalled}
                  <span class="module-badge installed">Installed</span>
                {/if}
              </div>
              <div class="module-author">{result.author}</div>
            </div>
            <p class="module-desc">{result.description || 'No description'}</p>
            <div class="gallery-meta">
              <span class="downloads">↓ {result.downloadCount.toLocaleString()}</span>
              <span class="published">{new Date(result.publishedDate).toLocaleDateString()}</span>
            </div>
            {#if !result.isInstalled}
              <button type="button" class="action-btn primary" onclick={() => installFromGallery(result.name)}>
                Install
              </button>
            {/if}
          </div>
        {/each}
      {/if}
    </div>
  {/if}
</div>

<style>
  .modules-panel {
    height: 100%;
    display: flex;
    flex-direction: column;
    background-color: var(--bg-secondary);
    border-left: 1px solid var(--border-color);
  }

  .panel-header {
    display: flex;
    justify-content: space-between;
    align-items: center;
    padding: var(--spacing-sm) var(--spacing-md);
    border-bottom: 1px solid var(--border-color);
    background-color: var(--bg-tertiary);
  }

  .panel-header h2 {
    margin: 0;
    font-size: 1em;
    font-weight: 600;
    color: var(--fg-primary);
  }

  .close-btn {
    background: none;
    border: none;
    font-size: 1.5em;
    color: var(--fg-muted);
    cursor: pointer;
    padding: 0 4px;
    line-height: 1;
  }

  .close-btn:hover {
    color: var(--fg-primary);
  }

  .status-toast {
    padding: var(--spacing-sm) var(--spacing-md);
    font-size: 0.85em;
    animation: slideIn 0.2s ease;
  }

  .status-toast.success {
    background-color: color-mix(in srgb, var(--accent-green) 20%, var(--bg-secondary));
    color: var(--accent-green);
    border-bottom: 1px solid var(--accent-green);
  }

  .status-toast.error {
    background-color: color-mix(in srgb, var(--accent-red) 20%, var(--bg-secondary));
    color: var(--accent-red);
    border-bottom: 1px solid var(--accent-red);
  }

  @keyframes slideIn {
    from {
      opacity: 0;
      transform: translateY(-10px);
    }
    to {
      opacity: 1;
      transform: translateY(0);
    }
  }

  .tabs {
    display: flex;
    border-bottom: 1px solid var(--border-color);
  }

  .tab {
    flex: 1;
    padding: var(--spacing-sm) var(--spacing-md);
    background: none;
    border: none;
    border-bottom: 2px solid transparent;
    color: var(--fg-muted);
    font-size: 0.9em;
    cursor: pointer;
    transition: all 0.15s;
  }

  .tab:hover {
    color: var(--fg-primary);
    background-color: var(--bg-hover);
  }

  .tab.active {
    color: var(--accent-blue);
    border-bottom-color: var(--accent-blue);
  }

  .filter-bar,
  .gallery-search {
    display: flex;
    gap: var(--spacing-sm);
    padding: var(--spacing-sm) var(--spacing-md);
    border-bottom: 1px solid var(--border-color);
  }

  .filter-input {
    flex: 1;
    padding: var(--spacing-xs) var(--spacing-sm);
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-primary);
    font-size: 0.9em;
  }

  .filter-input:focus {
    outline: none;
    border-color: var(--accent-blue);
  }

  .refresh-btn,
  .search-btn {
    padding: var(--spacing-xs) var(--spacing-sm);
    background-color: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    cursor: pointer;
    transition: all 0.15s;
  }

  .refresh-btn:hover,
  .search-btn:hover {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
  }

  .modules-list {
    flex: 1;
    overflow-y: auto;
    padding: var(--spacing-sm);
  }

  .loading,
  .empty {
    padding: var(--spacing-lg);
    text-align: center;
    color: var(--fg-muted);
  }

  .section {
    margin-bottom: var(--spacing-md);
  }

  .section-header {
    font-size: 0.8em;
    font-weight: 600;
    color: var(--fg-muted);
    text-transform: uppercase;
    letter-spacing: 0.05em;
    padding: var(--spacing-xs) var(--spacing-sm);
    margin-bottom: var(--spacing-xs);
  }

  .module-card {
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 6px;
    margin-bottom: var(--spacing-xs);
    overflow: hidden;
    transition: border-color 0.15s;
  }

  .module-card:hover {
    border-color: var(--fg-muted);
  }

  .module-card.expanded {
    border-color: var(--accent-blue);
  }

  .module-main {
    display: block;
    width: 100%;
    padding: var(--spacing-sm);
    cursor: pointer;
    background: none;
    border: none;
    text-align: left;
    font: inherit;
    color: inherit;
  }

  .module-main:hover {
    background-color: var(--bg-hover);
  }

  .module-main:focus {
    outline: none;
    background-color: var(--bg-hover);
  }

  .module-info {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    margin-bottom: 2px;
  }

  .module-name {
    font-weight: 600;
    color: var(--fg-primary);
  }

  .module-version {
    font-size: 0.85em;
    color: var(--fg-muted);
    font-family: var(--font-mono);
  }

  .module-badge {
    font-size: 0.7em;
    padding: 1px 6px;
    border-radius: 3px;
    text-transform: uppercase;
    font-weight: 600;
  }

  .module-badge.loaded {
    background-color: color-mix(in srgb, var(--accent-green) 20%, transparent);
    color: var(--accent-green);
  }

  .module-badge.installed {
    background-color: color-mix(in srgb, var(--accent-blue) 20%, transparent);
    color: var(--accent-blue);
  }

  .module-author {
    font-size: 0.85em;
    color: var(--fg-muted);
  }

  .module-details {
    padding: var(--spacing-sm);
    padding-top: 0;
    border-top: 1px solid var(--border-color);
    background-color: var(--bg-secondary);
  }

  .module-desc {
    margin: var(--spacing-sm) 0;
    font-size: 0.9em;
    color: var(--fg-secondary);
    line-height: 1.4;
  }

  .module-meta {
    display: flex;
    gap: var(--spacing-md);
    font-size: 0.8em;
    color: var(--fg-muted);
    margin-bottom: var(--spacing-sm);
  }

  .commands-list {
    margin: var(--spacing-sm) 0;
    font-size: 0.85em;
  }

  .commands {
    display: flex;
    flex-wrap: wrap;
    gap: 4px;
    margin-top: 4px;
  }

  .command-tag {
    padding: 2px 6px;
    background-color: var(--bg-tertiary);
    border-radius: 3px;
    font-family: var(--font-mono);
    font-size: 0.85em;
    color: var(--fg-secondary);
  }

  .command-more {
    padding: 2px 6px;
    color: var(--fg-muted);
    font-style: italic;
  }

  .module-actions {
    display: flex;
    gap: var(--spacing-sm);
    margin-top: var(--spacing-sm);
  }

  .action-btn {
    padding: var(--spacing-xs) var(--spacing-sm);
    background-color: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    font-size: 0.85em;
    cursor: pointer;
    transition: all 0.15s;
  }

  .action-btn:hover {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
  }

  .action-btn.primary {
    background-color: var(--accent-blue);
    border-color: var(--accent-blue);
    color: white;
  }

  .action-btn.primary:hover {
    background-color: color-mix(in srgb, var(--accent-blue) 80%, white);
  }

  .action-btn.danger {
    color: var(--accent-red);
    border-color: var(--accent-red);
  }

  .action-btn.danger:hover {
    background-color: color-mix(in srgb, var(--accent-red) 20%, var(--bg-tertiary));
  }

  .gallery-card {
    padding: var(--spacing-sm);
  }

  .gallery-card .module-main {
    padding: 0;
    margin-bottom: var(--spacing-xs);
  }

  .gallery-meta {
    display: flex;
    gap: var(--spacing-md);
    font-size: 0.8em;
    color: var(--fg-muted);
    margin: var(--spacing-xs) 0;
  }

  .downloads {
    color: var(--accent-green);
  }
</style>
