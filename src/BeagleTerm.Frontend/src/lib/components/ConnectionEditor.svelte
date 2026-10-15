<script lang="ts">
  import { onMount } from 'svelte';
  import { sessionStore } from '$lib/stores/session.svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import type { ConnectionProfile, TransportKind, AuthMethod, ProfileListResultPayload } from '$lib/types';

  interface Props {
    onClose: () => void;
  }

  let { onClose }: Props = $props();

  let selectedId = $state<string | null>(null);
  let formDirty = $state(false);
  let deleteConfirmId = $state<string | null>(null);
  let testResult = $state<{ ok: boolean; message: string } | null>(null);
  let wslDistros = $state<string[]>([]);
  let dockerContainers = $state<string[]>([]);
  let detectingWsl = $state(false);
  let detectingDocker = $state(false);
  let importing = $state(false);
  let importError = $state<string | null>(null);
  /** Ends an in-flight import's wait when the editor closes. */
  const lifetime = new AbortController();

  // Form fields
  let formName = $state('');
  let formKind = $state<TransportKind>('ssh');
  let formHostname = $state('');
  let formPort = $state(22);
  let formUsername = $state('');
  let formAuthMethod = $state<AuthMethod>('agent');
  let formIdentityFiles = $state('');
  let formSshConfigHost = $state('');
  let formDistro = $state('');
  let formContainer = $state('');
  let formColor = $state('');
  let formIcon = $state('');

  const colorSwatches = [
    '#569cd6', '#4ec9b0', '#ce9178', '#dcdcaa',
    '#c586c0', '#d16969', '#6a9955', '#b5cea8',
    '#9cdcfe', '#d7ba7d', '#f44747', '#608b4e'
  ];

  const kindLabels: Record<TransportKind, string> = {
    ssh: 'SSH',
    wsl: 'WSL',
    docker: 'Docker',
    local: 'Local'
  };

  const kindOrder: TransportKind[] = ['ssh', 'wsl', 'docker'];

  const profilesByKind = $derived(() => {
    const result: { kind: TransportKind; label: string; profiles: ConnectionProfile[] }[] = [];
    const byKind = sessionStore.profilesByKind;
    for (const kind of kindOrder) {
      const profiles = byKind[kind];
      if (profiles && profiles.length > 0) {
        result.push({ kind: kind as TransportKind, label: kindLabels[kind as TransportKind] ?? kind, profiles });
      }
    }
    return result;
  });

  const selectedProfile = $derived(
    selectedId ? sessionStore.profiles.find((p) => p.id === selectedId) ?? null : null
  );

  function loadFormFromProfile(profile: ConnectionProfile) {
    formName = profile.name;
    formKind = profile.transportKind;
    formHostname = profile.hostname ?? '';
    formPort = profile.port ?? 22;
    formUsername = profile.username ?? '';
    formAuthMethod = profile.authMethod ?? 'agent';
    formIdentityFiles = profile.identityFiles ?? '';
    formSshConfigHost = profile.sshConfigHost ?? '';
    formDistro = profile.distro ?? '';
    formContainer = profile.container ?? '';
    formColor = profile.color ?? '';
    formIcon = profile.icon ?? '';
    formDirty = false;
    testResult = null;
    deleteConfirmId = null;
  }

  function resetForm() {
    formName = '';
    formKind = 'ssh';
    formHostname = '';
    formPort = 22;
    formUsername = '';
    formAuthMethod = 'agent';
    formIdentityFiles = '';
    formSshConfigHost = '';
    formDistro = '';
    formContainer = '';
    formColor = '';
    formIcon = '';
    formDirty = false;
    testResult = null;
    deleteConfirmId = null;
  }

  function selectProfile(id: string) {
    selectedId = id;
    const profile = sessionStore.profiles.find((p) => p.id === id);
    if (profile) {
      loadFormFromProfile(profile);
    }
  }

  function handleAddNew() {
    selectedId = null;
    resetForm();
  }

  function markDirty() {
    formDirty = true;
    testResult = null;
  }

  function validate(): string | null {
    if (!formName.trim()) return 'Name is required';
    if (formKind === 'ssh') {
      if (!formHostname.trim() && !formSshConfigHost.trim()) {
        return 'Hostname or SSH Config Host is required';
      }
      if (formPort < 1 || formPort > 65535) return 'Port must be 1-65535';
    }
    if (formKind === 'wsl' && !formDistro.trim()) return 'Distro is required';
    if (formKind === 'docker' && !formContainer.trim()) return 'Container is required';
    return null;
  }

  function buildProfileData(): Partial<ConnectionProfile> {
    const base: Partial<ConnectionProfile> = {
      name: formName.trim(),
      transportKind: formKind,
      color: formColor || undefined,
      icon: formIcon || undefined
    };
    if (formKind === 'ssh') {
      base.hostname = formHostname.trim() || undefined;
      base.port = formPort;
      base.username = formUsername.trim() || undefined;
      base.authMethod = formAuthMethod;
      base.identityFiles = formIdentityFiles.trim() || undefined;
      base.sshConfigHost = formSshConfigHost.trim() || undefined;
    } else if (formKind === 'wsl') {
      base.distro = formDistro.trim() || undefined;
    } else if (formKind === 'docker') {
      base.container = formContainer.trim() || undefined;
    }
    return base;
  }

  function handleSave() {
    const error = validate();
    if (error) {
      testResult = { ok: false, message: error };
      return;
    }
    const data = buildProfileData();
    if (selectedId) {
      sessionStore.updateProfile(selectedId, data);
    } else {
      sessionStore.createProfile(data);
    }
    formDirty = false;
    testResult = { ok: true, message: 'Saved' };
  }

  function handleDelete() {
    if (!selectedId) return;
    if (deleteConfirmId !== selectedId) {
      deleteConfirmId = selectedId;
      return;
    }
    sessionStore.deleteProfile(selectedId);
    selectedId = null;
    resetForm();
  }

  function handleTestConnection() {
    const error = validate();
    if (error) {
      testResult = { ok: false, message: error };
      return;
    }
    testResult = { ok: true, message: 'Configuration valid' };
  }

  function handleCancel() {
    if (selectedProfile) {
      loadFormFromProfile(selectedProfile);
    } else {
      resetForm();
    }
  }

  /**
   * "Importing..." follows the request itself. It used to clear on a fixed 2s timer, so a slow
   * import read as done before it was and a failed one read as nothing at all. The store's
   * `importSshConfig` swallows the outcome, so the request is made here (same reply types) and
   * the store's list is refreshed on success.
   */
  async function handleImportSsh() {
    importing = true;
    importError = null;
    try {
      const outcome = await tryRequest<ProfileListResultPayload>('profile:import-ssh', {}, {
        resultTypes: ['profile:list:result'],
        errorTypes: ['profile:error'],
        signal: lifetime.signal
      });
      if (!outcome.ok) {
        if (outcome.error.code !== 'aborted') importError = `SSH import failed: ${outcome.error.message}`;
        return;
      }
      await sessionStore.loadProfiles();
    } finally {
      importing = false;
    }
  }

  async function handleDetectWsl() {
    detectingWsl = true;
    try {
      wslDistros = await sessionStore.detectWslDistros();
    } finally {
      detectingWsl = false;
    }
  }

  async function handleDetectDocker() {
    detectingDocker = true;
    try {
      dockerContainers = await sessionStore.detectDockerContainers();
    } finally {
      detectingDocker = false;
    }
  }

  function handleKeydown(e: KeyboardEvent) {
    if (e.key === 'Escape') {
      e.preventDefault();
      onClose();
    }
  }

  onMount(() => {
    if (sessionStore.profiles.length > 0) {
      selectProfile(sessionStore.profiles[0].id);
    }
    return () => lifetime.abort();
  });
</script>

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="overlay" onkeydown={handleKeydown} role="dialog" aria-label="Manage Connections" tabindex="-1">
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div class="editor-card" onclick={(e) => e.stopPropagation()} onkeydown={handleKeydown}>
    <div class="editor-header">
      <h2>Manage Connections</h2>
      <button type="button" class="close-btn" onclick={onClose} aria-label="Close">&times;</button>
    </div>

    <div class="editor-body">
      <!-- Left panel: profile list -->
      <div class="profile-list-panel">
        <div class="profile-list-actions">
          <button type="button" class="action-btn" onclick={handleAddNew}>+ Add</button>
          <button type="button" class="action-btn" onclick={handleImportSsh} disabled={importing}>
            {importing ? 'Importing...' : 'Import SSH'}
          </button>
        </div>
        <div class="detect-row">
          <button type="button" class="action-btn small" onclick={handleDetectWsl} disabled={detectingWsl}>
            {detectingWsl ? '...' : 'Detect WSL'}
          </button>
          <button type="button" class="action-btn small" onclick={handleDetectDocker} disabled={detectingDocker}>
            {detectingDocker ? '...' : 'Detect Docker'}
          </button>
        </div>
        {#if importError}
          <div class="test-result err import-error" role="alert">{importError}</div>
        {/if}

        <div class="profile-list">
          {#each profilesByKind() as group}
            <div class="list-section-header">{group.label}</div>
            {#each group.profiles as profile}
              <button
                type="button"
                class="profile-list-item"
                class:selected={selectedId === profile.id}
                onclick={() => selectProfile(profile.id)}
              >
                {#if profile.color}
                  <span class="color-dot" style:background-color={profile.color}></span>
                {/if}
                <span class="profile-name">{profile.name}</span>
              </button>
            {/each}
          {/each}

          {#if sessionStore.profiles.length === 0}
            <div class="empty-hint">No profiles yet. Add one or import from SSH config.</div>
          {/if}
        </div>
      </div>

      <!-- Right panel: edit form -->
      <div class="edit-panel">
        <div class="form-grid">
          <label class="form-label" for="ce-name">Name</label>
          <input
            id="ce-name"
            class="form-input"
            type="text"
            bind:value={formName}
            oninput={markDirty}
            placeholder="My Server"
            required
          />

          <label class="form-label" for="ce-kind">Kind</label>
          <select id="ce-kind" class="form-input" bind:value={formKind} onchange={markDirty}>
            {#each kindOrder as kind}
              <option value={kind}>{kindLabels[kind]}</option>
            {/each}
          </select>

          {#if formKind === 'ssh'}
            <label class="form-label" for="ce-hostname">Hostname</label>
            <input
              id="ce-hostname"
              class="form-input"
              type="text"
              bind:value={formHostname}
              oninput={markDirty}
              placeholder="example.com"
            />

            <label class="form-label" for="ce-port">Port</label>
            <input
              id="ce-port"
              class="form-input"
              type="number"
              min="1"
              max="65535"
              bind:value={formPort}
              oninput={markDirty}
            />

            <label class="form-label" for="ce-username">Username</label>
            <input
              id="ce-username"
              class="form-input"
              type="text"
              bind:value={formUsername}
              oninput={markDirty}
              placeholder="user"
            />

            <label class="form-label" for="ce-auth">Auth Method</label>
            <select id="ce-auth" class="form-input" bind:value={formAuthMethod} onchange={markDirty}>
              <option value="agent">SSH Agent</option>
              <option value="keyfile">Key File</option>
              <option value="password">Password</option>
            </select>

            {#if formAuthMethod === 'keyfile'}
              <label class="form-label" for="ce-identity">Identity File</label>
              <input
                id="ce-identity"
                class="form-input"
                type="text"
                bind:value={formIdentityFiles}
                oninput={markDirty}
                placeholder="~/.ssh/id_rsa"
              />
            {/if}

            <label class="form-label" for="ce-sshhost">SSH Config Host</label>
            <input
              id="ce-sshhost"
              class="form-input"
              type="text"
              bind:value={formSshConfigHost}
              oninput={markDirty}
              placeholder="my-host (from ~/.ssh/config)"
            />
          {/if}

          {#if formKind === 'wsl'}
            <label class="form-label" for="ce-distro">Distro</label>
            {#if wslDistros.length > 0}
              <select id="ce-distro" class="form-input" bind:value={formDistro} onchange={markDirty}>
                <option value="">Select distro...</option>
                {#each wslDistros as distro}
                  <option value={distro}>{distro}</option>
                {/each}
              </select>
            {:else}
              <input
                id="ce-distro"
                class="form-input"
                type="text"
                bind:value={formDistro}
                oninput={markDirty}
                placeholder="Ubuntu"
              />
            {/if}
          {/if}

          {#if formKind === 'docker'}
            <label class="form-label" for="ce-container">Container</label>
            {#if dockerContainers.length > 0}
              <select id="ce-container" class="form-input" bind:value={formContainer} onchange={markDirty}>
                <option value="">Select container...</option>
                {#each dockerContainers as container}
                  <option value={container}>{container}</option>
                {/each}
              </select>
            {:else}
              <input
                id="ce-container"
                class="form-input"
                type="text"
                bind:value={formContainer}
                oninput={markDirty}
                placeholder="my-container"
              />
            {/if}
          {/if}

          <!-- svelte-ignore a11y_label_has_associated_control -->
          <label class="form-label">Color</label>
          <div class="color-swatches">
            <button
              type="button"
              class="swatch none"
              class:selected={!formColor}
              onclick={() => { formColor = ''; markDirty(); }}
              aria-label="No color"
            ></button>
            {#each colorSwatches as color}
              <button
                type="button"
                class="swatch"
                class:selected={formColor === color}
                style:background-color={color}
                onclick={() => { formColor = color; markDirty(); }}
                aria-label="Color {color}"
              ></button>
            {/each}
          </div>

          <label class="form-label" for="ce-icon">Icon</label>
          <input
            id="ce-icon"
            class="form-input"
            type="text"
            bind:value={formIcon}
            oninput={markDirty}
            placeholder="Optional icon name"
          />
        </div>

        {#if testResult}
          <div class="test-result" class:ok={testResult.ok} class:err={!testResult.ok}>
            {testResult.message}
          </div>
        {/if}

        <div class="form-actions">
          {#if selectedId}
            <button
              type="button"
              class="action-btn delete-btn"
              onclick={handleDelete}
            >
              {deleteConfirmId === selectedId ? 'Confirm Delete' : 'Delete'}
            </button>
          {/if}
          <div class="form-actions-right">
            <button type="button" class="action-btn" onclick={handleTestConnection}>Test</button>
            <button type="button" class="action-btn" onclick={handleCancel} disabled={!formDirty}>Cancel</button>
            <button type="button" class="action-btn primary" onclick={handleSave} disabled={!formDirty && !!selectedId}>Save</button>
          </div>
        </div>
      </div>
    </div>
  </div>
</div>

<style>
  .overlay {
    position: fixed;
    inset: 0;
    z-index: 2000;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }

  .editor-card {
    background-color: var(--surface-raised);
    border: 1px solid var(--border);
    border-radius: 8px;
    box-shadow: 0 8px 32px var(--scrim-overlay);
    width: 90%;
    max-width: 700px;
    max-height: 80vh;
    display: flex;
    flex-direction: column;
    overflow: hidden;
  }

  .editor-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: 16px 20px;
    border-bottom: 1px solid var(--border);
    flex-shrink: 0;
  }

  .editor-header h2 {
    margin: 0;
    font-size: 1.1em;
    font-weight: 600;
    color: var(--text-primary);
  }

  .close-btn {
    background: transparent;
    border: none;
    color: var(--text-muted);
    font-size: 1.4em;
    cursor: pointer;
    padding: 0 4px;
    line-height: 1;
  }

  .close-btn:hover {
    color: var(--text-primary);
  }

  .editor-body {
    display: flex;
    flex: 1;
    min-height: 0;
    overflow: hidden;
  }

  /* Left panel */
  .profile-list-panel {
    width: 200px;
    flex-shrink: 0;
    border-right: 1px solid var(--border);
    display: flex;
    flex-direction: column;
    overflow: hidden;
  }

  .profile-list-actions {
    display: flex;
    gap: 4px;
    padding: 8px;
    flex-shrink: 0;
  }

  .detect-row {
    display: flex;
    gap: 4px;
    padding: 0 8px 8px;
    flex-shrink: 0;
  }

  .profile-list {
    flex: 1;
    overflow-y: auto;
    padding-bottom: 8px;
  }

  .list-section-header {
    padding: 6px 10px 2px;
    font-family: var(--font-mono, monospace);
    font-size: calc(var(--font-size, 13px) * 0.7);
    color: var(--text-muted);
    text-transform: uppercase;
    letter-spacing: 0.5px;
  }

  .profile-list-item {
    display: flex;
    align-items: center;
    gap: 6px;
    width: 100%;
    padding: 5px 10px;
    background: transparent;
    border: none;
    color: var(--text-primary);
    font-family: var(--font-mono, monospace);
    font-size: calc(var(--font-size, 13px) * 0.8);
    text-align: left;
    cursor: pointer;
    white-space: nowrap;
    overflow: hidden;
  }

  .profile-list-item:hover {
    background: var(--surface-hover);
  }

  .profile-list-item.selected {
    background: var(--surface-selected);
    color: var(--accent);
  }

  .color-dot {
    width: 6px;
    height: 6px;
    border-radius: 50%;
    flex-shrink: 0;
  }

  .profile-name {
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .empty-hint {
    padding: 12px 10px;
    color: var(--text-muted);
    font-size: calc(var(--font-size, 13px) * 0.8);
    font-family: var(--font-mono, monospace);
    text-align: center;
  }

  /* Right panel */
  .edit-panel {
    flex: 1;
    padding: 16px 20px;
    overflow-y: auto;
    display: flex;
    flex-direction: column;
  }

  .form-grid {
    display: grid;
    grid-template-columns: auto 1fr;
    gap: 8px 12px;
    align-items: center;
    flex: 1;
  }

  .form-label {
    font-family: var(--font-mono, monospace);
    font-size: calc(var(--font-size, 13px) * 0.85);
    color: var(--text-primary);
    text-align: right;
    white-space: nowrap;
  }

  .form-input {
    padding: 5px 8px;
    font-family: var(--font-mono, monospace);
    font-size: calc(var(--font-size, 13px) * 0.9);
    background-color: var(--surface-base);
    border: 1px solid var(--border);
    border-radius: 4px;
    color: var(--text-primary);
    outline: none;
    box-sizing: border-box;
    width: 100%;
  }

  .form-input:focus {
    border-color: var(--accent);
  }

  select.form-input {
    cursor: pointer;
  }

  .color-swatches {
    display: flex;
    gap: 4px;
    flex-wrap: wrap;
  }

  .swatch {
    width: 20px;
    height: 20px;
    border-radius: 3px;
    border: 2px solid transparent;
    cursor: pointer;
    padding: 0;
  }

  .swatch.none {
    background: var(--surface-base);
    border-color: var(--border);
    position: relative;
  }

  .swatch.none::after {
    content: '';
    position: absolute;
    inset: 2px;
    background: linear-gradient(135deg, transparent 45%, var(--text-muted) 45%, var(--text-muted) 55%, transparent 55%);
  }

  .swatch.selected {
    border-color: var(--text-primary);
  }

  .swatch:hover {
    border-color: var(--text-primary);
  }

  .test-result {
    margin-top: 12px;
    padding: 6px 10px;
    border-radius: 4px;
    font-family: var(--font-mono, monospace);
    font-size: calc(var(--font-size, 13px) * 0.85);
  }

  .test-result.ok {
    background-color: color-mix(in srgb, var(--intent-success) 15%, var(--surface-base));
    color: var(--intent-success);
  }

  .test-result.err {
    background-color: color-mix(in srgb, var(--intent-error) 15%, var(--surface-base));
    color: var(--intent-error);
  }

  .test-result.import-error {
    margin: 0 8px 8px;
    flex-shrink: 0;
    overflow-wrap: anywhere;
  }

  .form-actions {
    display: flex;
    align-items: center;
    justify-content: space-between;
    margin-top: 16px;
    flex-shrink: 0;
  }

  .form-actions-right {
    display: flex;
    gap: 8px;
    margin-left: auto;
  }

  .action-btn {
    padding: 5px 12px;
    border-radius: 4px;
    font-family: var(--font-mono, monospace);
    font-size: calc(var(--font-size, 13px) * 0.8);
    cursor: pointer;
    border: 1px solid var(--border);
    background-color: transparent;
    color: var(--text-primary);
    white-space: nowrap;
  }

  .action-btn:hover:not(:disabled) {
    background-color: var(--surface-hover);
  }

  .action-btn:disabled {
    opacity: 0.4;
    cursor: default;
  }

  .action-btn.small {
    padding: 3px 8px;
    font-size: calc(var(--font-size, 13px) * 0.7);
  }

  .action-btn.primary {
    background-color: var(--accent);
    color: var(--text-on-accent);
    border-color: var(--accent);
    font-weight: 500;
  }

  .action-btn.primary:hover:not(:disabled) {
    background-color: color-mix(in srgb, var(--accent) 85%, white);
  }

  .delete-btn {
    color: var(--intent-error);
    border-color: var(--intent-error);
  }

  .delete-btn:hover:not(:disabled) {
    background-color: color-mix(in srgb, var(--intent-error) 15%, var(--surface-base));
  }
</style>
