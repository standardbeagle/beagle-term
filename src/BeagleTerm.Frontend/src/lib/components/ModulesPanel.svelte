<script lang="ts">
  import { count, dateText, compareNames } from '$lib/utils/formats.svelte';
  import { shouldYieldToTerminal } from '$lib/utils/terminal-focus';
  import { onMount, untrack } from 'svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import type {
    PSModule,
    ModulesListPayload,
    ModuleInstallResultPayload,
    ModuleUpdateResultPayload,
    ModuleSearchResultPayload,
    PSModuleGalleryResult
  } from '$lib/types';

  interface Props {
    /**
     * The session manager whose modules this panel shows and changes. Every request names it:
     * an unnamed one is answered by whichever manager the backend registered first, which is how
     * "Remove" could uninstall a module from a host the user was not looking at.
     */
    sessionManagerId?: string;
    onClose: () => void;
  }

  let { sessionManagerId, onClose }: Props = $props();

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

  let destroyed = false;
  let statusTimer: ReturnType<typeof setTimeout> | null = null;
  const lifetime = new AbortController();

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
    return () => {
      destroyed = true;
      lifetime.abort();
      if (statusTimer !== null) clearTimeout(statusTimer);
    };
  });

  // The list belongs to one session: a foreground switch shows the new session's modules, and the
  // gallery's "Installed" marks (computed against the old host) are dropped with it.
  $effect(() => {
    void sessionManagerId;
    untrack(() => {
      expandedModule = null;
      galleryResults = [];
      galleryLoading = false;
      void loadModules();
    });
  });

  /** True while a reply for `owner` is still about what the panel shows. */
  function stillOwnedBy(owner: string | undefined): boolean {
    return !destroyed && owner === sessionManagerId;
  }

  async function loadModules() {
    const owner = sessionManagerId;
    if (!owner) {
      modules = [];
      loading = false;
      return;
    }

    loading = true;
    const outcome = await tryRequest<ModulesListPayload>(
      'modules:list',
      { sessionManagerId: owner },
      { resultTypes: ['modules:list:result'], signal: lifetime.signal }
    );
    if (!stillOwnedBy(owner)) return;

    loading = false;
    if (!outcome.ok) {
      modules = [];
      if (outcome.error.code !== 'aborted') {
        showStatus('error', `Failed to load modules: ${outcome.error.message}`);
      }
      return;
    }
    // Name, then newest version first, so a module's versions sit together in a stable order.
    modules = [...outcome.value.modules].sort((a, b) =>
      compareNames(a.name, b.name) ||
      b.version.localeCompare(a.version, undefined, { numeric: true }) ||
      a.path.localeCompare(b.path)
    );
  }

  /**
   * One module operation against the panel's session. A reply reporting `success: false` settles
   * as a failure (rpc's errorField), as do a backend error, a dropped link and silence — none of
   * which the old broadcast listeners could see.
   */
  async function runOperation<T>(
    method: string,
    name: string,
    extra: Record<string, unknown>,
    failure: string,
    success: (result: T) => string
  ) {
    const owner = sessionManagerId;
    if (!owner) {
      showStatus('error', `${failure}: no session is connected`);
      return;
    }

    const outcome = await tryRequest<T>(
      method,
      { name, ...extra, sessionManagerId: owner },
      { resultTypes: [`${method}:result`], signal: lifetime.signal }
    );
    if (!stillOwnedBy(owner)) return;

    if (!outcome.ok) {
      if (outcome.error.code !== 'aborted') showStatus('error', `${failure}: ${outcome.error.message}`);
      return;
    }
    showStatus('success', success(outcome.value));
    void loadModules();
  }

  function showStatus(type: 'success' | 'error', message: string) {
    if (destroyed) return;
    operationStatus = { type, message };
    if (statusTimer !== null) clearTimeout(statusTimer);
    statusTimer = setTimeout(() => {
      statusTimer = null;
      if (destroyed) return;
      operationStatus = null;
    }, 4000);
  }

  /**
   * One row is one installed COPY of a module: name, version and where it lives. The list holds
   * every installed version (and the same version can sit in two module directories), so the
   * name alone identified several rows at once — duplicate each-keys, and an action taken on
   * "v2.1" that named no version and so acted on whichever one the host picked, or on all of them.
   */
  function moduleKey(mod: PSModule): string {
    return `${mod.name}\n${mod.version}\n${mod.path}`;
  }

  function toggleExpand(mod: PSModule) {
    const key = moduleKey(mod);
    expandedModule = expandedModule === key ? null : key;
  }

  function withDependencies(message: string, dependencies: string[] | undefined): string {
    return dependencies?.length ? `${message} (with ${dependencies.join(', ')})` : message;
  }

  function importModule(mod: PSModule) {
    const label = `"${mod.name}" v${mod.version}`;
    void runOperation('modules:import', mod.name, { version: mod.version },
      `Failed to import ${label}`, () => `Module ${label} imported successfully`);
  }

  // Update is about the module, not the row: it installs the gallery's latest beside what is there.
  function updateModule(mod: PSModule) {
    void runOperation<ModuleUpdateResultPayload>('modules:update', mod.name, {},
      `Failed to update "${mod.name}"`,
      (r) => r.alreadyCurrent
        ? `Module "${mod.name}" is already at the latest version (v${r.newVersion})`
        : withDependencies(`Module "${mod.name}" updated to v${r.newVersion}`, r.installedDependencies));
  }

  function removeModule(mod: PSModule) {
    const label = `"${mod.name}" v${mod.version}`;
    if (confirm(`Remove module ${label}? This will uninstall that version from this session's host.`)) {
      void runOperation('modules:remove', mod.name, { version: mod.version, path: mod.path },
        `Failed to remove ${label}`, () => `Module ${label} removed`);
    }
  }

  async function searchGallery() {
    const query = galleryQuery.trim();
    if (!query) return;

    const owner = sessionManagerId;
    galleryLoading = true;
    const outcome = await tryRequest<ModuleSearchResultPayload>(
      'modules:search',
      { query, ...(owner ? { sessionManagerId: owner } : {}) },
      { resultTypes: ['modules:search:result'], signal: lifetime.signal }
    );
    if (!stillOwnedBy(owner)) return;

    galleryLoading = false;
    if (!outcome.ok) {
      galleryResults = [];
      if (outcome.error.code !== 'aborted') {
        showStatus('error', `Gallery search failed: ${outcome.error.message}`);
      }
      return;
    }
    galleryResults = outcome.value.results;
  }

  function installFromGallery(name: string) {
    void runOperation<ModuleInstallResultPayload>('modules:install', name, { scope: 'CurrentUser' },
      `Failed to install "${name}"`,
      (r) => withDependencies(`Module "${name}" v${r.installedVersion} installed`, r.installedDependencies));
  }

  function handleKeydown(event: KeyboardEvent) {
    // A side panel sits beside a live terminal that can keep focus; Escape typed there is the
    // program's (vim, Claude Code), not a request to close this panel.
    if (shouldYieldToTerminal(event)) return;
    // Escape that the command bar used (a typed line, its error) is used up: one press does one thing.
    if (event.key === 'Escape' && !event.defaultPrevented) {
      onClose();
    }
  }
</script>

<svelte:window onkeydown={handleKeydown} />

<div class="modules-panel">
  <div class="panel-header">
    <h2>PowerShell Modules</h2>
    <button data-panel-close type="button" class="close-btn" onclick={onClose} title="Close (Esc)">×</button>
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
      <button type="button" class="refresh-btn" onclick={() => loadModules()} title="Refresh">
        ↻
      </button>
    </div>

    <div class="modules-list">
      {#if loading}
        <div class="loading">Loading modules...</div>
      {:else if filteredModules.length === 0}
        <div class="empty">
          {!sessionManagerId
            ? 'No session connected'
            : filter ? 'No modules match your filter' : 'No modules installed'}
        </div>
      {:else}
        {#if loadedModules.length > 0}
          <div class="section">
            <div class="section-header">Loaded ({loadedModules.length})</div>
            {#each loadedModules as mod (moduleKey(mod))}
              <div class="module-card" class:expanded={expandedModule === moduleKey(mod)}>
                <button type="button" class="module-main" onclick={() => toggleExpand(mod)}>
                  <div class="module-info">
                    <span class="module-name">{mod.name}</span>
                    <span class="module-version">v{mod.version}</span>
                    <span class="module-badge loaded">Loaded</span>
                  </div>
                  <div class="module-author">{mod.author || 'Unknown author'}</div>
                </button>
                {#if expandedModule === moduleKey(mod)}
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
                      <button type="button" class="action-btn" onclick={() => updateModule(mod)}>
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
            {#each availableModules as mod (moduleKey(mod))}
              <div class="module-card" class:expanded={expandedModule === moduleKey(mod)}>
                <button type="button" class="module-main" onclick={() => toggleExpand(mod)}>
                  <div class="module-info">
                    <span class="module-name">{mod.name}</span>
                    <span class="module-version">v{mod.version}</span>
                  </div>
                  <div class="module-author">{mod.author || 'Unknown author'}</div>
                </button>
                {#if expandedModule === moduleKey(mod)}
                  <div class="module-details">
                    <p class="module-desc">{mod.description || 'No description available'}</p>
                    <div class="module-meta">
                      <span class="meta-item">Type: {mod.moduleType}</span>
                      <span class="meta-item">Commands: {mod.exportedCommands?.length ?? 0}</span>
                    </div>
                    <div class="module-actions">
                      <button type="button" class="action-btn primary" onclick={() => importModule(mod)}>
                        Import
                      </button>
                      <button type="button" class="action-btn" onclick={() => updateModule(mod)}>
                        Update
                      </button>
                      <button type="button" class="action-btn danger" onclick={() => removeModule(mod)}>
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
              <span class="downloads">↓ {count(result.downloadCount)}</span>
              <span class="published">{dateText(new Date(result.publishedDate).getTime())}</span>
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

  .module-main:is(:hover, :focus) :is(.module-version, .module-author) {
    color: var(--rail-meta-front);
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
    color: var(--text-on-accent);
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
