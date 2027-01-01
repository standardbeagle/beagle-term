<script lang="ts">
  import { onMount, tick } from 'svelte';
  import { sessionStore } from '$lib/stores/session.svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import type { ConnectionProfile, TransportKind, AuthMethod, ProfileListResultPayload } from '$lib/types';
  import {
    buildPsRemoteOptions,
    defaultPsRemoteOptions,
    parsePsRemoteOptions,
    skipsCertificateChecks,
    type PsRemoteOptions
  } from '$lib/utils/psremote-options';
  import { focusTrap } from '$lib/utils/focus-trap';
  import ColorSwatches from './connection-editor/ColorSwatches.svelte';
  import ProfileList from './connection-editor/ProfileList.svelte';
  import PsRemoteFields from './connection-editor/PsRemoteFields.svelte';
  import PsRemoteSessions from './PsRemoteSessions.svelte';

  interface Props {
    onClose: () => void;
    /**
     * Start on a NEW profile filled in from this (the picker's "Save as profile…" for a host typed
     * into its Host box). Nothing is saved until Save is pressed.
     */
    draft?: Partial<ConnectionProfile> | null;
  }

  let { onClose, draft = null }: Props = $props();

  let selectedId = $state<string | null>(null);
  let formDirty = $state(false);
  let deleteConfirmId = $state<string | null>(null);
  let testResult = $state<{ ok: boolean; message: string } | null>(null);
  let wslDistros = $state<string[]>([]);
  /** Why detection found nothing usable ("WSL isn't responding — …"); null when WSL answered. */
  let wslMessage = $state<string | null>(null);
  let detectingWsl = $state(false);
  /** A save or delete is out; the form stays as typed until it is answered. */
  let saving = $state(false);
  let deleting = $state(false);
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
  /** A PowerShell remoting profile's options; stored as a query string in `authMethod`. */
  let psOpts = $state<PsRemoteOptions>(defaultPsRemoteOptions());
  /**
   * The saved profile's URI, for listing its disconnected sessions: only for a saved, unedited
   * WinRM profile (SSH remoting has no disconnected sessions). The daemon parses and validates it.
   */
  const savedPsRemoteUri = $derived.by(() => {
    const p = selectedProfile;
    if (!p || p.transportKind !== 'psremote' || formDirty || !p.hostname) return null;
    const opts = parsePsRemoteOptions(p.authMethod as string | undefined);
    if (opts.transport === 'ssh') return null;
    const user = p.username ? `${encodeURIComponent(p.username)}@` : '';
    const port = p.port && p.port > 0 ? `:${p.port}` : '';
    const query = (p.authMethod as string | undefined) ?? '';
    return `psremote://${user}${p.hostname}${port}${query ? `?${query}` : ''}`;
  });
  /** Mosh starts with an SSH sign-in, so its profile has SSH's fields. */
  const signsInOverSsh = $derived(formKind === 'ssh' || formKind === 'mosh');
  const psInsecure = $derived(formKind === 'psremote' && psOpts.transport !== 'ssh' && skipsCertificateChecks(psOpts));

  const kindLabels: Record<TransportKind, string> = {
    ssh: 'SSH',
    wsl: 'WSL',
    docker: 'Docker',
    local: 'Local',
    mosh: 'Mosh',
    psremote: 'PowerShell Remoting'
  };

  /**
   * Kinds a profile can be created as. Docker is not one of them: a container has no BeagleTerm
   * session server, so a saved container profile cannot connect (the backend refuses it with
   * the reason). It used to be offered and saved, and every connect then failed.
   */
  const creatableKinds: TransportKind[] = ['ssh', 'mosh', 'wsl', 'psremote'];

  const selectedProfile = $derived(
    selectedId ? sessionStore.profiles.find((p) => p.id === selectedId) ?? null : null
  );

  /**
   * An imported profile mirrors a `Host` block in ~/.ssh/config. The backend refuses to change
   * or delete it (the next import would undo the change, and the file is the source of truth),
   * so the form shows it read-only and says where to edit it instead of offering a Save that
   * can only fail.
   */
  const isImported = $derived(!!selectedProfile?.sshConfigHost);

  // "Always show": the profile's host stays in the rail whatever is open or connected (profile:pin).
  let pinning = $state(false);
  let pinError = $state<string | null>(null);
  async function togglePin(id: string, alwaysShow: boolean) {
    pinning = true;
    pinError = null;
    const outcome = await sessionStore.setAlwaysShow(id, alwaysShow);
    pinning = false;
    if (!outcome.ok && outcome.error.code !== 'aborted') pinError = outcome.error.message;
  }

  /** The kinds the Kind select offers: an existing profile keeps showing its own kind. */
  const kindChoices = $derived(
    creatableKinds.includes(formKind) ? creatableKinds : [...creatableKinds, formKind]
  );

  /** Which filling of the form this is: a save's answer is about the one it was sent from. */
  let filled = 0;

  function loadFormFromProfile(profile: ConnectionProfile) {
    filled++;
    formName = profile.name;
    formKind = profile.transportKind;
    formHostname = profile.hostname ?? '';
    formPort = profile.port ?? 22;
    formUsername = profile.username ?? '';
    if (profile.transportKind === 'psremote') {
      // Port 0 is "the transport's default" (5985 / 5986 / 22); the options live in authMethod.
      psOpts = parsePsRemoteOptions(profile.authMethod as string | undefined);
      formAuthMethod = 'agent';
    } else {
      psOpts = defaultPsRemoteOptions();
      formAuthMethod = profile.authMethod ?? 'agent';
    }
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
    filled++;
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
    psOpts = defaultPsRemoteOptions();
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

  /**
   * SSH's port (22) is not WinRM's: switching to PowerShell Remoting with the SSH default still in
   * the field moves it to 0, "the transport's default" (5985, 5986 with TLS, 22 over SSH).
   */
  function handleKindChange() {
    if (formKind === 'psremote' && formPort === 22) formPort = 0;
    else if (signsInOverSsh && formPort === 0) formPort = 22;
    markDirty();
  }

  /**
   * The same rules the backend applies (`ConnectionProfileService.Validate`), so a form that
   * passes here is not refused there. In particular the hostname is required: an alias from
   * ~/.ssh/config goes IN the hostname field and the backend resolves it. "SSH Config Host"
   * used to be a second, editable way to name the host, which the backend dropped on receipt
   * and then refused the profile for having no hostname.
   */
  function validate(): string | null {
    if (!formName.trim()) return 'Name is required';
    if (signsInOverSsh) {
      if (!formHostname.trim()) {
        return 'Hostname is required (a host name, an address, or a Host alias from ~/.ssh/config)';
      }
      if (!Number.isInteger(formPort) || formPort < 1 || formPort > 65535) return 'Port must be 1-65535';
    }
    if (formKind === 'psremote') {
      if (!formHostname.trim()) return 'Computer name is required';
      if (!Number.isInteger(formPort) || formPort < 0 || formPort > 65535) {
        return 'Port must be 0 (the default) or 1-65535';
      }
      if (psOpts.credential === 'secret' && !psOpts.secretName.trim()) {
        return 'Name the BeagleTerm secret that holds the password';
      }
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
    if (signsInOverSsh) {
      base.hostname = formHostname.trim() || undefined;
      base.port = formPort;
      base.username = formUsername.trim() || undefined;
      base.authMethod = formAuthMethod;
      base.identityFiles = formIdentityFiles.trim() || undefined;
      // Never sent: it is the import's provenance, set only by importing (see validate()).
    } else if (formKind === 'psremote') {
      base.hostname = formHostname.trim() || undefined;
      base.port = formPort;
      base.username = formUsername.trim() || undefined;
      // The backend parses and validates this with the same reader a psremote:// URI uses.
      base.authMethod = buildPsRemoteOptions(psOpts) as AuthMethod;
    } else if (formKind === 'wsl') {
      base.distro = formDistro.trim() || undefined;
    } else if (formKind === 'docker') {
      base.container = formContainer.trim() || undefined;
    }
    return base;
  }

  /**
   * "Saved" follows the backend's answer. It used to be shown — and the dirty flag cleared —
   * the moment the request was sent, so a refused save (validation, a read-only profile, a
   * storage error) discarded nothing visibly and lost the edits on the next selection. Now a
   * refusal keeps every field as typed, still dirty, with the backend's reason under the form.
   */
  async function handleSave() {
    if (saving) return;
    const error = validate();
    if (error) {
      testResult = { ok: false, message: error };
      return;
    }
    const data = buildProfileData();
    const editingId = selectedId;
    const from = filled;
    saving = true;
    testResult = null;
    try {
      const outcome = editingId
        ? await sessionStore.updateProfile(editingId, data, { signal: lifetime.signal })
        : await sessionStore.createProfile(data, { signal: lifetime.signal });
      if (!outcome.ok) {
        // Aborted: the editor closed under its own save. Nothing is left to show it on.
        if (outcome.error.code !== 'aborted') {
          testResult = {
            ok: false,
            message: from === filled ? `Not saved: ${outcome.error.message}` : `${data.name} was not saved: ${outcome.error.message}`
          };
        }
        return;
      }
      // The user chose another connection meanwhile. Its form is not the saved one's: naming the saved profile here
      // would write that form over it at the next Save.
      if (from !== filled) {
        // Away and back to the one being saved: it was filled in from what was stored before, which the next Save would
        // write back over this one.
        if (editingId && selectedId === editingId && !formDirty) {
          loadFormFromProfile(outcome.value);
          testResult = { ok: true, message: 'Saved' };
        }
        return;
      }
      // A created profile is now the one being edited, so a second Save updates it rather
      // than creating a duplicate.
      if (!editingId) selectedId = outcome.value.id;
      formDirty = false;
      testResult = { ok: true, message: 'Saved' };
    } finally {
      saving = false;
    }
  }

  async function handleDelete() {
    if (!selectedId || deleting) return;
    if (deleteConfirmId !== selectedId) {
      deleteConfirmId = selectedId;
      return;
    }
    const id = selectedId;
    const name = formName;
    deleting = true;
    testResult = null;
    try {
      const outcome = await sessionStore.deleteProfile(id, { signal: lifetime.signal });
      if (!outcome.ok) {
        if (outcome.error.code !== 'aborted') {
          deleteConfirmId = null;
          testResult = { ok: false, message: selectedId === id ? `Not deleted: ${outcome.error.message}` : `${name} was not deleted: ${outcome.error.message}` };
        }
        return;
      }
      if (selectedId === id) {
        selectedId = null;
        resetForm();
      }
    } finally {
      deleting = false;
    }
  }

  /**
   * Checks the form, and only the form — named for what it does. It was labelled "Test" and
   * answered "Configuration valid" without contacting anything, which read as a successful
   * connection test for a host that might not exist. A real test is a connect: the picker's.
   */
  function handleCheckFields() {
    const error = validate();
    if (error) {
      testResult = { ok: false, message: error };
      return;
    }
    testResult = {
      ok: true,
      message: 'Fields look valid. The connection itself is not tested here — connect from the picker to try it.'
    };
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
      const found = await sessionStore.detectWsl();
      wslDistros = found.distros;
      wslMessage = found.message;
    } finally {
      detectingWsl = false;
    }
  }

  function handleKeydown(e: KeyboardEvent) {
    if (e.key === 'Escape') {
      e.preventDefault();
      onClose();
    }
  }

  function loadDraft(d: Partial<ConnectionProfile>) {
    handleAddNew();
    formName = d.name ?? '';
    formKind = d.transportKind ?? 'ssh';
    formHostname = d.hostname ?? '';
    formPort = d.port ?? 22;
    formUsername = d.username ?? '';
    formAuthMethod = d.authMethod ?? 'agent';
    formDistro = d.distro ?? '';
    // Unsaved: Save is enabled and Cancel goes back to an empty form.
    formDirty = true;
  }

  let dialogEl: HTMLElement | undefined = $state();

  // A button that disables itself as it is pressed (Import SSH, Detect WSL, Save) drops the focus, and Escape then went
  // past the dialog. Taken back only from nowhere: by the time an import ends the user may be somewhere else.
  $effect(() => {
    void [importing, detectingWsl, saving, deleting, pinning, formDirty];
    void tick().then(() => {
      const active = document.activeElement;
      if (!active || active === document.body || (dialogEl?.contains(active) && active.matches(':disabled'))) {
        dialogEl?.focus({ preventScroll: true });
      }
    });
  });

  onMount(() => {
    // The user opened it, so it has the keyboard, from a terminal too: Escape and what was typed went to the program
    // behind it. After the tick, when the picker it was opened from is gone.
    void tick().then(() => { if (!dialogEl?.contains(document.activeElement)) dialogEl?.focus({ preventScroll: true }); });
    if (draft) {
      loadDraft(draft);
    } else if (sessionStore.profiles.length > 0) {
      selectProfile(sessionStore.profiles[0].id);
    }
    return () => lifetime.abort();
  });
</script>

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="overlay" onkeydown={handleKeydown} role="dialog" aria-modal="true" aria-label="Manage Connections" tabindex="-1"
  bind:this={dialogEl} use:focusTrap>
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div class="editor-card" onclick={(e) => e.stopPropagation()} onkeydown={handleKeydown}>
    <div class="editor-header">
      <h2>Manage Connections</h2>
      <button data-panel-close type="button" class="close-btn" onclick={onClose} aria-label="Close">&times;</button>
    </div>

    <div class="editor-body">
      <!-- Left panel: profile list -->
      <ProfileList {kindLabels} {selectedId} {importing} {importError} {detectingWsl}
        onAdd={handleAddNew} onImportSsh={handleImportSsh} onDetectWsl={handleDetectWsl} onSelect={selectProfile} />

      <!-- Right panel: edit form -->
      <div class="edit-panel">
        {#if isImported}
          <div class="form-notice imported-notice" role="note">
            Imported from ~/.ssh/config (Host <code>{formSshConfigHost}</code>). It connects through that
            Host block and cannot be changed or deleted here — edit ~/.ssh/config, then Import SSH again.
          </div>
        {/if}
        {#if psInsecure}
          <div class="form-notice insecure-notice" role="alert" data-testid="psremote-insecure">
            Insecure: certificate checks are off for this profile, so the connection cannot prove it
            reached {formHostname || 'this computer'}. Use only for a lab or a host you are setting up.
          </div>
        {/if}
        {#if formKind === 'docker'}
          <div class="form-notice docker-notice" role="note">
            Container connections cannot be opened yet: a container has no BeagleTerm session server.
            Run <code>docker exec -it {formContainer || '<container>'} sh</code> in a terminal instead.
            New profiles can be SSH or WSL.
          </div>
        {/if}
        <fieldset class="form-grid" disabled={isImported || saving}>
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
          <select id="ce-kind" class="form-input" bind:value={formKind} onchange={handleKindChange}>
            {#each kindChoices as kind}
              <option value={kind} disabled={!creatableKinds.includes(kind)}>{kindLabels[kind]}</option>
            {/each}
          </select>

          {#if formKind === 'mosh'}
            <div class="form-notice" data-testid="mosh-about">
              Signs in over SSH, then keeps a terminal open through sleep, a changed network and packet loss. The host needs
              mosh and open UDP ports 60000-61000. It sends the current screen, so not everything that scrolls by is kept.
            </div>
          {/if}
          {#if signsInOverSsh}
            <label class="form-label" for="ce-hostname">Hostname</label>
            <input
              id="ce-hostname"
              class="form-input"
              type="text"
              bind:value={formHostname}
              oninput={markDirty}
              placeholder="example.com or a ~/.ssh/config Host alias"
              required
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

            {#if formSshConfigHost}
              <!-- Provenance, shown and never edited: only an import sets it. -->
              <label class="form-label" for="ce-sshhost">SSH Config Host</label>
              <input id="ce-sshhost" class="form-input" type="text" value={formSshConfigHost} readonly />
            {/if}
          {/if}

          {#if formKind === 'psremote'}
            <PsRemoteFields bind:hostname={formHostname} bind:port={formPort} bind:username={formUsername} bind:options={psOpts} onChange={markDirty} />
          {/if}

          {#if formKind === 'wsl'}
            <label class="form-label" for="ce-distro">Distro</label>
            {#if wslMessage}
              <div class="form-hint form-hint--warn" data-testid="wsl-detect-message">{wslMessage}</div>
            {/if}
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
            <input
              id="ce-container"
              class="form-input"
              type="text"
              bind:value={formContainer}
              oninput={markDirty}
              placeholder="my-container"
            />
          {/if}

          <!-- svelte-ignore a11y_label_has_associated_control -->
          <label class="form-label">Color</label>
          <ColorSwatches color={formColor} onPick={(color) => { formColor = color; markDirty(); }} />

          <label class="form-label" for="ce-icon">Icon</label>
          <input
            id="ce-icon"
            class="form-input"
            type="text"
            bind:value={formIcon}
            oninput={markDirty}
            placeholder="Optional icon name"
          />
        </fieldset>

        {#if selectedProfile?.connectionKey}
          <!-- Its own act, saved at once and outside the form: pinning is the user's choice for any
               profile, an imported one included, and is not part of an edit. -->
          <label class="form-check pin-check" data-testid="profile-always-show">
            <input
              type="checkbox"
              checked={!!selectedProfile.alwaysShow}
              disabled={pinning}
              onchange={(e) => void togglePin(selectedProfile.id, (e.currentTarget as HTMLInputElement).checked)}
            />
            Always show in the sidebar, connected or not
          </label>
          {#if pinError}<div class="form-hint--warn" role="alert">{pinError}</div>{/if}
        {/if}

        {#if testResult}
          <div
            class="test-result"
            class:ok={testResult.ok}
            class:err={!testResult.ok}
            role={testResult.ok ? 'status' : 'alert'}
          >
            {testResult.message}
          </div>
        {/if}

        {#if savedPsRemoteUri && selectedProfile}
          <PsRemoteSessions uri={savedPsRemoteUri} connectionKey={selectedProfile.connectionKey} hostLabel={selectedProfile.hostname ?? ''} />
        {/if}

        <div class="form-actions">
          {#if selectedId && !isImported}
            <button
              type="button"
              class="action-btn delete-btn"
              onclick={handleDelete}
              disabled={deleting || saving}
            >
              {deleting ? 'Deleting...' : deleteConfirmId === selectedId ? 'Confirm Delete' : 'Delete'}
            </button>
          {/if}
          {#if !isImported}
            <div class="form-actions-right">
              <button type="button" class="action-btn check-btn" onclick={handleCheckFields}>Check fields</button>
              <button type="button" class="action-btn" onclick={handleCancel} disabled={!formDirty || saving}>Cancel</button>
              <button
                type="button"
                class="action-btn primary"
                onclick={handleSave}
                disabled={saving || (!formDirty && !!selectedId)}
              >{saving ? 'Saving...' : 'Save'}</button>
            </div>
          {/if}
        </div>
      </div>
    </div>
  </div>
</div>

<style>
  .form-hint--warn {
    font-size: 0.85em;
    color: var(--warning, #d97706);
    margin: 2px 0 4px;
  }

  .overlay {
    outline: none;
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
    min-width: 28px;
    min-height: 28px;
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
    /* A fieldset, so `disabled` covers every control at once; drop its default chrome. */
    border: 0;
    margin: 0;
    padding: 0;
    min-width: 0;
  }

  .form-notice {
    margin-bottom: 12px;
    padding: 6px 10px;
    border-radius: 4px;
    font-family: var(--font-mono, monospace);
    font-size: calc(var(--font-size, 13px) * 0.8);
    color: var(--text-primary);
    background-color: var(--surface-base);
    border: 1px solid var(--border);
    overflow-wrap: anywhere;
  }

  /* The fields of a kind can be in a component of their own (PsRemoteFields.svelte). */
  .form-grid :global(.form-label) {
    font-family: var(--font-mono, monospace);
    font-size: calc(var(--font-size, 13px) * 0.85);
    color: var(--text-primary);
    text-align: right;
    white-space: nowrap;
  }

  .form-grid :global(.form-input) {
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

  .form-grid :global(.form-input:focus) {
    border-color: var(--accent);
  }

  .form-grid :global(select.form-input) {
    cursor: pointer;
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
  .edit-panel :global(.form-check) {
    display: flex;
    align-items: center;
    gap: 6px;
    font-size: 12px;
  }

  .pin-check {
    margin: 10px 0 2px;
  }

  .insecure-notice {
    border-color: var(--intent-error);
    color: var(--intent-error);
  }

  /* A half-width window: the list above the form. Beside it, its 200 px left the fields too narrow to read a host in. */
  @media (max-width: 620px) {
    .editor-body { flex-direction: column; overflow-y: auto; }
    .edit-panel { flex: none; overflow-y: visible; }
    .form-actions, .form-actions-right { flex-wrap: wrap; gap: 8px; }
  }
  /* A short one (a laptop at 200 %) gives the dialog what height there is. */
  @media (max-height: 600px) {
    .editor-card { max-height: 96vh; }
  }
</style>
