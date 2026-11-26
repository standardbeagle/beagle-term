<script lang="ts">
  /**
   * Settings → Secrets (docs/design/secrets/SPEC.md §8.1). Enter a key once; every terminal on a
   * host its scope allows starts with it in its environment. Values go out in one `secret:put` and
   * are never shown again — rotating means typing a new one.
   */
  import { onMount } from 'svelte';
  import {
    secretsStore,
    isValidSecretName,
    describeScope,
    hostScope,
    SCOPE_LOCAL,
    SCOPE_ALL_HOSTS,
    staleProcesses,
    orphanedUsage,
    processCount,
    type SecretInfo,
    type SecretDelivery,
  } from '$lib/stores/secrets.svelte';
  import { connectionStore, LOCAL_CONNECTION_KEY } from '$lib/stores/connection.svelte';

  /** Null: no form open. `existing`: rotating or editing that secret. */
  let form = $state<null | { existing: SecretInfo | null }>(null);
  let name = $state('');
  let value = $state('');
  let envName = $state('');
  let description = $state('');
  let delivery = $state<SecretDelivery>('auto');
  let scopes = $state<string[]>([SCOPE_LOCAL]);
  let hostDraft = $state('');
  let saving = $state(false);
  let confirmDelete = $state<string | null>(null);

  onMount(() => {
    void secretsStore.refresh();
  });

  /** Hosts worth offering as a chip: the ones connected now and the ones already lent to. */
  const knownHosts = $derived.by(() => {
    const keys = new Set<string>();
    for (const key of connectionStore.connectionStates.keys())
      if (key && key !== LOCAL_CONNECTION_KEY) keys.add(key);
    for (const s of secretsStore.secrets)
      for (const key of Object.keys(s.lastUsed ?? {})) if (key !== LOCAL_CONNECTION_KEY) keys.add(key);
    return [...keys].sort();
  });

  const nameError = $derived(name && !isValidSecretName(name) ? 'Letters, digits and _ only; not starting with a digit' : null);
  const envError = $derived(envName && !isValidSecretName(envName) ? 'Not a valid environment variable name' : null);
  const canSave = $derived(
    !saving && !!name && !nameError && !envError && scopes.length > 0 && (form?.existing ? true : value.length > 0)
  );

  function openNew() {
    form = { existing: null };
    name = '';
    value = '';
    envName = '';
    description = '';
    delivery = 'auto';
    scopes = [SCOPE_LOCAL];
    hostDraft = '';
  }

  function openEdit(s: SecretInfo) {
    form = { existing: s };
    name = s.name;
    value = '';
    envName = s.envName === s.name ? '' : s.envName;
    description = s.description ?? '';
    delivery = s.delivery;
    scopes = [...s.scopes];
    hostDraft = '';
  }

  function close() {
    form = null;
    value = '';
  }

  function toggleScope(scope: string) {
    scopes = scopes.includes(scope) ? scopes.filter((s) => s !== scope) : [...scopes, scope];
  }

  function addHost() {
    const key = hostDraft.trim();
    if (!key) return;
    const scope = hostScope(key);
    if (!scopes.includes(scope)) scopes = [...scopes, scope];
    hostDraft = '';
  }

  async function save() {
    if (!canSave || !form) return;
    saving = true;
    const ok = await secretsStore.save(
      {
        name,
        value: value || undefined,
        envName: envName || name,
        description,
        delivery,
        scopes,
      },
      !!form.existing
    );
    saving = false;
    // The typed value is dropped either way; a failed save is retyped, never kept around.
    value = '';
    if (ok) form = null;
  }

  async function remove(n: string) {
    confirmDelete = null;
    await secretsStore.remove(n);
  }

  function lastUsedText(s: SecretInfo): string {
    const entries = Object.entries(s.lastUsed ?? {});
    if (entries.length === 0) return 'Not used yet';
    entries.sort((a, b) => b[1].localeCompare(a[1]));
    const [host, when] = entries[0];
    return `Last lent to ${host === LOCAL_CONNECTION_KEY ? 'this computer' : host}, ${new Date(when).toLocaleString()}`;
  }
</script>

<section class="field">
  <div class="field-desc">
    Keep API keys and tokens here once. Each new terminal on a host a secret is allowed on starts with
    it as an environment variable, on this computer, in WSL and over SSH. Nothing is written on the
    remote host: it holds the value in memory for 12 hours at most and renews it while you are
    connected. Terminal output that shows a value is masked as <code>‹secret:NAME›</code>.
    {#if secretsStore.protection}
      <br />
      {#if secretsStore.protection === 'keychain'}
        The vault key is in your macOS login keychain.
      {:else if secretsStore.protection === 'libsecret'}
        The vault key is in your desktop keyring (Secret Service).
      {:else if secretsStore.osProtected}
        The vault is protected by your Windows account.
      {:else}
        The vault key is a file only your user can read. Anyone who can read your files can open it.
      {/if}
    {/if}
  </div>

  {#if secretsStore.error}
    <div class="error" role="alert">{secretsStore.error}</div>
  {/if}

  {#if !secretsStore.unavailable}
    {#if secretsStore.secrets.length === 0 && !secretsStore.loading}
      <div class="empty">No secrets yet.</div>
    {:else}
      <ul class="secret-list" aria-label="Secrets">
        {#each secretsStore.secrets as s (s.name)}
          <li class="secret">
            <div class="secret-main">
              <div class="secret-name">
                <code>{s.envName}</code>
                {#if s.envName !== s.name}<span class="muted">({s.name})</span>{/if}
                {#if s.delivery === 'on-request'}<span class="badge">on request</span>{/if}
                {#if !s.redacted}<span class="badge warn" title="Values under 8 characters are not masked in output">not masked</span>{/if}
              </div>
              {#if s.description}<div class="muted">{s.description}</div>{/if}
              <div class="chips">
                {#each s.scopes as scope (scope)}<span class="chip">{describeScope(scope)}</span>{/each}
              </div>
              <div class="muted small">{lastUsedText(s)}</div>
              {#if staleProcesses(s, secretsStore.usage).length > 0}
                {@const stale = staleProcesses(s, secretsStore.usage)}
                <div class="small stale" title={stale.map((p) => `${p.connectionKey}: ${p.processId}`).join('\n')}>
                  {processCount(stale.length)} still run with the previous value — restart them to pick up the new one
                </div>
              {/if}
            </div>
            <div class="secret-actions">
              <button type="button" class="reset-btn" onclick={() => openEdit(s)}>Edit</button>
              {#if confirmDelete === s.name}
                <button type="button" class="reset-btn danger" onclick={() => remove(s.name)}>Delete {s.name}</button>
                <button type="button" class="reset-btn" onclick={() => (confirmDelete = null)}>Cancel</button>
              {:else}
                <button type="button" class="reset-btn" onclick={() => (confirmDelete = s.name)}>Delete</button>
              {/if}
            </div>
          </li>
        {/each}
      </ul>
    {/if}

    {#each orphanedUsage(secretsStore.secrets, secretsStore.usage) as gone (gone.name)}
      <div class="small stale" title={gone.processes.map((p) => `${p.connectionKey}: ${p.processId}`).join('\n')}>
        <code>{gone.name}</code> was removed, but {processCount(gone.processes.length)} started with it still run and keep its value
      </div>
    {/each}

    {#if !form}
      <button type="button" class="reset-btn" onclick={openNew}>Add secret</button>
    {:else}
      <form class="secret-form" onsubmit={(e) => { e.preventDefault(); void save(); }}>
        <label class="field-inline">
          <span>Name</span>
          <input class="field-input" bind:value={name} disabled={!!form.existing} placeholder="OPENAI_API_KEY"
            autocomplete="off" spellcheck="false" aria-invalid={!!nameError} />
        </label>
        {#if nameError}<div class="hint-error">{nameError}</div>{/if}

        <label class="field-inline">
          <span>{form.existing ? 'New value' : 'Value'}</span>
          <input class="field-input" type="password" bind:value={value} autocomplete="new-password"
            spellcheck="false" placeholder={form.existing ? 'Leave empty to keep the current value' : ''} />
        </label>

        <label class="field-inline">
          <span>Variable</span>
          <input class="field-input" bind:value={envName} placeholder={name || 'same as name'}
            autocomplete="off" spellcheck="false" aria-invalid={!!envError} />
        </label>
        {#if envError}<div class="hint-error">{envError}</div>{/if}

        <label class="field-inline">
          <span>Description</span>
          <input class="field-input" bind:value={description} maxlength="500" />
        </label>

        <div class="field-inline">
          <span>Delivery</span>
          <label class="radio-text"><input type="radio" bind:group={delivery} value="auto" /> Every new terminal</label>
          <label class="radio-text"><input type="radio" bind:group={delivery} value="on-request" /> Only when asked for</label>
        </div>

        <div class="field-inline scopes" role="group" aria-label="Where it may be used">
          <span>Allowed on</span>
          <div class="chips">
            <button type="button" class="chip toggle" aria-pressed={scopes.includes(SCOPE_LOCAL)} onclick={() => toggleScope(SCOPE_LOCAL)}>This computer</button>
            <button type="button" class="chip toggle" aria-pressed={scopes.includes(SCOPE_ALL_HOSTS)} onclick={() => toggleScope(SCOPE_ALL_HOSTS)}>Every remote host</button>
            {#each knownHosts as key (key)}
              <button type="button" class="chip toggle" aria-pressed={scopes.includes(hostScope(key))} onclick={() => toggleScope(hostScope(key))}>{key}</button>
            {/each}
            {#each scopes.filter((s) => s.startsWith('host:') && !knownHosts.includes(s.slice(5))) as scope (scope)}
              <button type="button" class="chip toggle" aria-pressed="true" onclick={() => toggleScope(scope)}>{describeScope(scope)}</button>
            {/each}
          </div>
        </div>
        <div class="field-inline">
          <span></span>
          <input class="field-input" bind:value={hostDraft} placeholder="user@host:22 or wsl:Ubuntu"
            onkeydown={(e) => { if (e.key === 'Enter') { e.preventDefault(); addHost(); } }} />
          <button type="button" class="reset-btn" onclick={addHost} disabled={!hostDraft.trim()}>Add host</button>
        </div>
        {#if scopes.length === 0}<div class="hint-error">Choose at least one place it may be used</div>{/if}

        <div class="field-inline">
          <span></span>
          <button type="submit" class="reset-btn primary" disabled={!canSave}>{saving ? 'Saving…' : 'Save'}</button>
          <button type="button" class="reset-btn" onclick={close}>Cancel</button>
        </div>
      </form>
    {/if}
  {/if}
</section>

<style>
  .field-desc { font-size: 0.85em; color: var(--text-subtle); margin-bottom: 12px; line-height: 1.4; }
  .field-inline { display: flex; align-items: center; gap: var(--spacing-sm); margin-top: var(--spacing-sm); }
  .field-inline > span:first-child { min-width: 7rem; color: var(--text-muted); font-size: 0.9em; }
  .field-input {
    background-color: var(--surface-base); color: var(--text-primary); border: 1px solid var(--border);
    border-radius: var(--border-radius); padding: 6px 8px; font-size: 0.95em; min-width: 16rem;
  }
  .reset-btn {
    margin-top: var(--spacing-sm); background: transparent; border: 1px solid var(--border);
    border-radius: var(--border-radius); color: var(--text-muted); padding: 6px 10px; cursor: pointer;
  }
  .reset-btn:hover:not(:disabled) { color: var(--text-primary); border-color: var(--border-strong); }
  .reset-btn:disabled { opacity: 0.5; cursor: default; }
  .reset-btn.primary { color: var(--text-primary); border-color: var(--accent, var(--border-strong)); }
  .reset-btn.danger { color: var(--intent-error); border-color: var(--intent-error); }
  .radio-text { display: inline-flex; align-items: center; gap: 4px; font-size: 0.9em; color: var(--text-primary); }
  code { font-family: var(--font-mono, monospace); font-size: 0.9em; background-color: var(--surface-base); padding: 1px 4px; border-radius: 3px; }
  .secret-list { list-style: none; padding: 0; margin: 0 0 var(--spacing-sm); }
  .secret {
    display: flex; justify-content: space-between; gap: var(--spacing-sm); padding: 10px 0;
    border-bottom: 1px solid var(--border);
  }
  .secret-main { display: flex; flex-direction: column; gap: 4px; min-width: 0; }
  .secret-name { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
  .secret-actions { display: flex; gap: 6px; align-items: flex-start; flex-shrink: 0; }
  .secret-actions .reset-btn { margin-top: 0; }
  .muted { color: var(--text-muted); font-size: 0.85em; }
  .small { font-size: 0.8em; }
  .stale { color: var(--warning, #c69026); margin-top: 2px; }
  .chips { display: flex; flex-wrap: wrap; gap: 4px; }
  .chip {
    font-size: 0.8em; padding: 2px 8px; border-radius: 999px; border: 1px solid var(--border);
    color: var(--text-muted); background: transparent;
  }
  .chip.toggle { cursor: pointer; }
  .chip.toggle[aria-pressed='true'] { color: var(--text-primary); border-color: var(--accent, var(--border-strong)); background: var(--surface-base); }
  .badge { font-size: 0.75em; padding: 1px 6px; border-radius: 3px; border: 1px solid var(--border); color: var(--text-muted); }
  .badge.warn { color: var(--warning, #c69026); border-color: var(--warning, #c69026); }
  .error { color: var(--intent-error); font-size: 0.9em; margin-bottom: var(--spacing-sm); }
  .hint-error { color: var(--intent-error); font-size: 0.8em; margin-left: calc(7rem + var(--spacing-sm)); }
  .empty { color: var(--text-muted); font-size: 0.9em; margin-bottom: var(--spacing-sm); }
  .secret-form { margin-top: var(--spacing-sm); padding-top: var(--spacing-sm); border-top: 1px solid var(--border); }
</style>
