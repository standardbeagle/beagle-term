<script lang="ts">
  /**
   * Settings → Secrets (docs/design/secrets/SPEC.md §8.1) on the shared collection editor. Enter a
   * key once; every terminal on a host its scope allows starts with it. Values go out in one
   * `secret:put` and are never shown again — changing one means typing a new one.
   */
  import { full } from '$lib/utils/formats.svelte';
  import { onMount } from 'svelte';
  import {
    secretsStore,
    isValidSecretName,
    describeScope,
    hostScope,
    resolveHostKey,
    SCOPE_LOCAL,
    SCOPE_ALL_HOSTS,
    staleProcesses,
    commitAliases,
    MAX_ALIASES,
    orphanedUsage,
    processCount,
    valueSetText,
    savedSecretText,
    pastedSecretValue,
    type SecretInfo,
    type SecretDelivery,
  } from '$lib/stores/secrets.svelte';
  import { secretConsentStore } from '$lib/stores/secret-consent.svelte';
  import { connectionStore, LOCAL_CONNECTION_KEY } from '$lib/stores/connection.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import SettingGroup from './kit/SettingGroup.svelte';
  import CollectionEditor from './kit/CollectionEditor.svelte';
  import Field from './kit/Field.svelte';
  import RadioList from './kit/RadioList.svelte';
  import TagListInput from './kit/TagListInput.svelte';
  import SecretsBackupSettings from './SecretsBackupSettings.svelte';

  interface SecretDraft {
    name: string;
    /** Typed value; required to create, and to edit only once "Replace the value" is chosen. */
    value: string;
    replaceValue: boolean;
    /** The other variables it is set as, besides its name. */
    aliases: string[];
    /** Typed in the alias box but not yet added; Save keeps it. */
    aliasText: string;
    description: string;
    delivery: SecretDelivery;
    scopes: string[];
  }

  // Editor-local UI state, reset each time an editor opens (createDraft/editDraft run on open).
  let showValue = $state(false);
  let hostDraft = $state('');
  let hostProblem = $state<string | null>(null);
  let hostNote = $state<string | null>(null);
  /** The backup section's restore panel is open (the empty state offers it). */
  let restoreOpen = $state(false);
  /** Whether the last successful save stored a new value (for what Save then says). */
  let lastValueReplaced = false;
  /** "Keep current value" was pressed: focus goes back to the Replace value button it hid. */
  let focusReplace = $state(false);

  /** Why the last "Answer now" could not ask. Its host may have left the list with it, so it is not said in the host's line. */
  let askProblem = $state<{ name: string; text: string } | null>(null);
  async function askAgain(name: string, host: string) {
    askProblem = null;
    const problem = await secretConsentStore.askAgain(host, name);
    if (problem) askProblem = { name, text: `${hostLabelOf(host)}: ${problem}` };
  }

  /** Focus an element as it appears, when asked to (the field Replace value reveals, and back). */
  function focusIf(node: HTMLElement, when: boolean) {
    if (when) queueMicrotask(() => node.focus());
  }

  onMount(() => {
    void secretsStore.refresh();
  });

  /** Hosts worth offering: the ones connected now and the ones a secret was already lent to. */
  const knownHosts = $derived.by(() => {
    const keys = new Set<string>();
    for (const key of connectionStore.connectionStates.keys())
      if (key && key !== LOCAL_CONNECTION_KEY) keys.add(key);
    for (const s of secretsStore.secrets)
      for (const key of Object.keys(s.lastUsed ?? {})) if (key !== LOCAL_CONNECTION_KEY) keys.add(key);
    return [...keys].sort();
  });

  function resetEditorUi() {
    showValue = false;
    hostDraft = '';
    hostProblem = null;
    hostNote = null;
    focusReplace = false;
  }

  function createDraft(): SecretDraft {
    resetEditorUi();
    return { name: '', value: '', replaceValue: true, aliases: [], aliasText: '', description: '', delivery: 'auto', scopes: [SCOPE_LOCAL] };
  }

  function editDraft(s: SecretInfo): SecretDraft {
    resetEditorUi();
    return {
      name: s.name,
      value: '',
      replaceValue: false,
      aliases: [...(s.aliases ?? [])],
      aliasText: '',
      description: s.description ?? '',
      delivery: s.delivery,
      scopes: [...s.scopes],
    };
  }

  function validate(d: SecretDraft, ctx: { mode: 'create' | 'edit'; submitted: boolean }): Record<string, string> {
    const e: Record<string, string> = {};
    if (ctx.mode === 'create') {
      if (!d.name) { if (ctx.submitted) e.name = 'Give the secret a name.'; }
      else if (!isValidSecretName(d.name)) e.name = 'Letters, digits and _ only, not starting with a digit.';
      else if (secretsStore.secrets.some((s) => s.name === d.name)) e.name = `${d.name} already exists — edit it instead.`;
    }
    if (d.replaceValue && !d.value && ctx.submitted) e.value = ctx.mode === 'create' ? 'Paste the value.' : 'Paste the new value, or keep the current one.';
    const aliases = commitAliases(d.name, d.aliases, d.aliasText);
    const bad = aliases.filter((a) => !isValidSecretName(a));
    if (bad.length > 0) e.aliases = `Not a valid environment variable name: ${bad.join(', ')}.`;
    else if (aliases.length > MAX_ALIASES) e.aliases = `At most ${MAX_ALIASES} aliases.`;
    if (d.scopes.length === 0) e.scopes = 'Choose at least one place it may be used.';
    return e;
  }

  async function save(d: SecretDraft, mode: 'create' | 'edit'): Promise<string | null> {
    const replacing = d.replaceValue && !!d.value;
    const ok = await secretsStore.save(
      {
        name: d.name,
        value: replacing ? d.value : undefined,
        aliases: commitAliases(d.name, d.aliases, d.aliasText),
        description: d.description,
        delivery: d.delivery,
        scopes: d.scopes,
      },
      mode === 'edit'
    );
    // The typed value is dropped either way; a failed save is retyped, never kept around.
    d.value = '';
    showValue = false;
    lastValueReplaced = ok && replacing;
    return ok ? null : (secretsStore.error ?? 'Could not save the secret.');
  }

  /**
   * A paste in the edit panel while the value is hidden behind Replace value: it was meant as the new
   * value, so open the field and put it there instead of dropping it. A paste into another field
   * (description, alias, host) is that field's.
   */
  function pasteIntoValue(d: SecretDraft, mode: 'create' | 'edit', event: ClipboardEvent) {
    if (mode !== 'edit' || d.replaceValue) return;
    const target = event.target;
    if (target instanceof HTMLElement && target.closest('input, textarea, [contenteditable="true"]')) return;
    const text = event.clipboardData?.getData('text/plain') ?? '';
    if (!text) return;
    event.preventDefault();
    focusReplace = false;
    d.replaceValue = true;
    d.value = pastedSecretValue(text);
  }

  async function remove(s: SecretInfo): Promise<string | null> {
    return (await secretsStore.remove(s.name)) ? null : (secretsStore.error ?? 'Could not delete the secret.');
  }

  function toggleScope(d: SecretDraft, scope: string) {
    d.scopes = d.scopes.includes(scope) ? d.scopes.filter((s) => s !== scope) : [...d.scopes, scope];
  }

  async function addHost(d: SecretDraft) {
    const typed = hostDraft;
    const r = await resolveHostKey(typed);
    // Typed over while the backend answered: that answer is for text no longer in the box.
    if (hostDraft !== typed) return;
    if ('error' in r) {
      hostProblem = r.error;
      hostNote = null;
      return;
    }
    const scope = hostScope(r.key);
    if (!d.scopes.includes(scope)) d.scopes = [...d.scopes, scope];
    hostProblem = null;
    hostNote = r.note ?? (knownHosts.includes(r.key)
      ? null
      : `Added ${r.key}. BeagleTerm has not connected to it yet; it gets the key once you connect with exactly that user, host and port.`);
    hostDraft = '';
  }

  /** The vault's own conflicts (it decides them) that involve this secret. */
  function conflictsOf(s: SecretInfo) {
    return secretsStore.conflicts.filter((c) => c.secrets.includes(s.name));
  }

  function lastUsedText(s: SecretInfo): string {
    const entries = Object.entries(s.lastUsed ?? {});
    if (entries.length === 0) return 'Not used yet';
    entries.sort((a, b) => b[1].localeCompare(a[1]));
    const [host, when] = entries[0];
    return `Last lent to ${host === LOCAL_CONNECTION_KEY ? 'this computer' : hostLabelOf(host)}, ${full(new Date(when).getTime())}`;
  }

  const protectionText = $derived(
    secretsStore.protection === 'passphrase' ? 'TEST UNLOCK: the vault key is wrapped with the E2E test passphrase, not your OS account.'
    : secretsStore.protection === 'keychain' ? 'The vault key is in your macOS login keychain.'
    : secretsStore.protection === 'libsecret' ? 'The vault key is in your desktop keyring (Secret Service).'
    : secretsStore.osProtected ? 'The vault is protected by your Windows account.'
    : secretsStore.protection ? 'The vault key is a file only your user can read: anyone who can read your files can open it.'
    : ''
  );
</script>

{#snippet intro()}
  API keys and tokens, entered once and lent to the hosts you allow. Values are never shown again.
  {protectionText}
  <details class="how">
    <summary>How secrets reach terminals</summary>
    <p>
      <strong>Every new terminal</strong>: a terminal started on an allowed host has the secret as an environment
      variable — on this computer, in WSL and over SSH. <strong>Only when asked</strong>: nothing is in the
      environment; a program gets it with <code>bctl secret run NAME -- command</code>.
    </p>
    <p>
      Nothing is written on a remote host: it holds the value in memory for 12 hours at most and renews it while
      you are connected. Terminal output that shows a value is masked as <code>‹secret:NAME›</code>. A process
      keeps the value it started with, so after changing one, restart what uses it.
    </p>
  </details>
{/snippet}

{#snippet emptyState()}
  No secrets yet. Add an API key or token once here, instead of exporting it from a shell profile.
  Moving from another computer?
  <button type="button" class="sk-btn sk-btn-quiet" onclick={() => (restoreOpen = true)} data-testid="secrets-empty-restore">Restore from backup</button>
{/snippet}

{#snippet secretRow(s: SecretInfo)}
  {@const stale = staleProcesses(s, secretsStore.usage)}
  <div class="name-line">
    <code class="var">{s.name}</code>
    {#each s.aliases ?? [] as alias (alias)}<code class="var alias" title="Also set as {alias}">{alias}</code>{/each}
    <span class="sk-badge">{s.delivery === 'on-request' ? 'only when asked' : s.delivery === 'auto-agents' ? 'new terminals and agents' : 'every new terminal'}</span>
    {#if !s.redacted}<span class="sk-badge warn" title="Values under 8 characters are not masked in terminal output">not masked</span>{/if}
  </div>
  {#if s.description}<div class="sk-muted">{s.description}</div>{/if}
  {#each conflictsOf(s) as c (c.variable)}
    <div class="sk-warn">{c.secrets.join(' and ')} both set <code>{c.variable}</code>, so it is set as neither. Remove it from one of them.</div>
  {/each}
  <div class="chips" aria-label="Allowed on">
    {#each s.scopes as scope (scope)}<span class="sk-chip">{describeScope(scope)}</span>{/each}
  </div>
  {#each secretConsentStore.waiting.filter((w) => w.name === s.name) as w (w.connectionKey)}
    {@const host = hostLabelOf(w.connectionKey)}
    <div class="sk-warn waiting" data-testid="secret-waiting">
      <span>{w.denied ? `Not on ${host}: you chose Deny there.` : `Not on ${host} yet: it waits for your answer.`}</span>
      <button type="button" class="sk-btn" onclick={() => askAgain(s.name, w.connectionKey)}
        aria-label={`${w.denied ? 'Ask again' : 'Answer now'}: ${s.name} on ${host}`}>{w.denied ? 'Ask again' : 'Answer now'}</button>
    </div>
  {/each}
  {#if askProblem?.name === s.name}<div class="sk-error" role="alert">{askProblem.text}</div>{/if}
  <div class="sk-hint">{lastUsedText(s)}</div>
  {#if stale.length > 0}
    <div class="sk-warn" title={stale.map((p) => `${hostLabelOf(p.connectionKey)}: ${p.processId}`).join('\n')}>
      {processCount(stale.length)} still run with the previous value — restart them to pick up the new one.
    </div>
  {/if}
{/snippet}

{#snippet newValueField(d: SecretDraft, errors: Record<string, string>, mode: 'create' | 'edit')}
  <Field label={mode === 'edit' ? 'New value' : 'Value'} error={errors.value}
    hint={mode === 'edit' ? 'Replaces the stored value when you save. Running processes keep the old one until restarted.' : 'Stored encrypted; it is never shown again after you save.'}>
    {#snippet children({ id, describedBy, invalid })}
      <div class="value-line">
        <!-- In edit mode this field appears because Replace value was pressed: typing goes here. -->
        <input {id} class="sk-input mono" type={showValue ? 'text' : 'password'} bind:value={d.value}
          use:focusIf={mode === 'edit'}
          autocomplete="new-password" spellcheck="false" aria-describedby={describedBy} aria-invalid={invalid} />
        <button type="button" class="sk-btn sk-btn-quiet" aria-pressed={showValue} aria-controls={id}
          onclick={() => (showValue = !showValue)}>{showValue ? 'Hide' : 'Show'}</button>
        {#if mode === 'edit'}
          <button type="button" class="sk-btn sk-btn-quiet"
            onclick={() => { d.replaceValue = false; d.value = ''; showValue = false; focusReplace = true; }}>Keep current value</button>
        {/if}
      </div>
    {/snippet}
  </Field>
{/snippet}

{#snippet secretEditor({ draft: d, errors, mode, item }: { draft: SecretDraft; errors: Record<string, string>; mode: 'create' | 'edit'; item: SecretInfo | null })}
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div class="secret-editor" onpaste={(e) => pasteIntoValue(d, mode, e)}>
  {#if mode === 'edit'}
    <!-- Replacing the value is what an edit is usually for, so it leads the panel. -->
    <div class="value-block">
      {#if d.replaceValue}
        {@render newValueField(d, errors, mode)}
      {:else}
        {@const setText = item ? valueSetText(item) : ''}
        <Field label="Value" hint="The stored value is never shown. To change it, replace it with a new one.">
          {#snippet children({ id, describedBy })}
            <div class="value-line">
              <output {id} class="stored" aria-describedby={describedBy}>
                <span class="dots" aria-hidden="true">••••••••</span>
                <span>Stored{setText ? `, ${setText}` : ''}</span>
              </output>
              <button type="button" class="sk-btn sk-btn-primary replace" use:focusIf={focusReplace}
                data-testid="secret-replace-value"
                onclick={() => { focusReplace = false; d.replaceValue = true; }}>Replace value</button>
            </div>
          {/snippet}
        </Field>
      {/if}
    </div>
  {/if}

  <div class="editor-grid">
    <Field label="Name" error={errors.name}
      hint={mode === 'edit' ? 'A name cannot be changed. To rename, add a new secret and delete this one.' : 'The environment variable it is set as.'}>
      {#snippet children({ id, describedBy, invalid })}
        <input {id} class="sk-input mono" bind:value={d.name} disabled={mode === 'edit'} autocomplete="off" spellcheck="false"
          placeholder="OPENAI_API_KEY" aria-describedby={describedBy} aria-invalid={invalid} />
      {/snippet}
    </Field>

    {#if mode === 'create'}
      {@render newValueField(d, errors, mode)}
    {/if}

    <Field label="Aliases" optional error={errors.aliases} hint="Also set as these environment variables, for projects that expect a different name.">
      {#snippet children({ id, describedBy, invalid })}
        <TagListInput bind:values={d.aliases} bind:pending={d.aliasText} {id} {describedBy} {invalid} noun="alias"
          max={MAX_ALIASES} placeholder="CLAUDE_API_KEY" />
      {/snippet}
    </Field>

    <Field label="Description" optional hint="What it is for, so you know later whether it is safe to delete.">
      {#snippet children({ id, describedBy })}
        <input {id} class="sk-input" bind:value={d.description} maxlength="500" aria-describedby={describedBy} />
      {/snippet}
    </Field>
  </div>

  <Field label="Delivery" group>
    {#snippet children({ describedBy })}
      <RadioList
        label="Delivery"
        {describedBy}
        value={d.delivery}
        onChange={(v) => (d.delivery = v)}
        options={[
          { value: 'auto', label: 'Every new terminal', hint: 'Set in the environment of each terminal started on an allowed host. Any program in that terminal can read it. A terminal started as an agent (claude, codex) does not get it, unless its host still runs an older session server.' },
          { value: 'auto-agents', label: 'Every new terminal, agents too', hint: 'As above, and agents get it at their start. An agent can print a key or send it on.' },
          { value: 'on-request', label: 'Only when asked', hint: 'Not in any environment. A program gets it with bctl secret run. Better for keys that can change production.' },
        ]}
      />
    {/snippet}
  </Field>

  <Field label="Allowed on" group error={errors.scopes} warning={hostNote}>
    {#snippet children()}
      {@const all = d.scopes.includes(SCOPE_ALL_HOSTS)}
      <div class="scopes">
        <label class="check">
          <input type="checkbox" checked={d.scopes.includes(SCOPE_LOCAL)} onchange={() => toggleScope(d, SCOPE_LOCAL)} />
          <span>This computer <span class="sk-hint">— terminals on the machine running this window</span></span>
        </label>
        <label class="check">
          <input type="checkbox" checked={all} onchange={() => toggleScope(d, SCOPE_ALL_HOSTS)} />
          <span>Every remote host <span class="sk-hint">— all WSL and SSH hosts, also ones you connect to later; you are asked once for each</span></span>
        </label>
        {#each [...new Set([...knownHosts, ...d.scopes.filter((s) => s.startsWith('host:')).map((s) => s.slice(5))])].sort() as key (key)}
          <label class="check host" class:covered={all}>
            <input type="checkbox" checked={all || d.scopes.includes(hostScope(key))} disabled={all}
              onchange={() => toggleScope(d, hostScope(key))} />
            <!-- The computer's name, then the exact key the scope matches (user, host and port). -->
            {#if hostLabelOf(key) !== key}<span class="host-name">{hostLabelOf(key)}</span>{/if}
            <code>{key}</code>
            {#if all}<span class="sk-hint">included in every remote host</span>
            {:else if !knownHosts.includes(key)}<span class="sk-hint">not connected yet</span>{/if}
          </label>
        {/each}
        {#if !all}
          <div class="add-host">
            <input class="sk-input mono" bind:value={hostDraft} placeholder="user@host:22, an SSH alias, or a WSL distro name"
              aria-label="Another host" aria-invalid={!!hostProblem}
              oninput={() => (hostProblem = null)}
              onkeydown={(e) => { if (e.key === 'Enter') { e.preventDefault(); addHost(d); } }} />
            <button type="button" class="sk-btn" onclick={() => addHost(d)} disabled={!hostDraft.trim()}>Add host</button>
          </div>
          {#if hostProblem}<div class="sk-error" role="alert">{hostProblem}</div>{/if}
        {/if}
      </div>
    {/snippet}
  </Field>
  </div>
{/snippet}

<SettingGroup title="Secrets" description={intro}>
  {#if secretsStore.unavailable}
    <div class="sk-error" role="alert">{secretsStore.error ?? 'The secrets vault is not available on this computer.'}</div>
  {:else}
    <CollectionEditor
      items={secretsStore.secrets}
      getKey={(s) => s.name}
      noun="secret"
      itemLabel={(s) => s.name}
      searchText={(s) => `${s.name} ${(s.aliases ?? []).join(' ')} ${s.description ?? ''} ${s.scopes.join(' ')}`}
      empty={emptyState}
      loading={secretsStore.loading}
      {createDraft}
      {editDraft}
      {validate}
      {save}
      savedText={(d, mode) => savedSecretText(d.name, mode, lastValueReplaced)}
      {remove}
      removeWarning={() => 'The value is erased from the vault and cannot be recovered. Processes already running keep it until they exit.'}
      row={secretRow}
      editor={secretEditor}
    />
    {#each orphanedUsage(secretsStore.secrets, secretsStore.usage) as gone (gone.name)}
      <div class="sk-warn orphan" title={gone.processes.map((p) => `${hostLabelOf(p.connectionKey)}: ${p.processId}`).join('\n')}>
        <code>{gone.name}</code> was deleted, but {processCount(gone.processes.length)} started with it still run and keep its value.
      </div>
    {/each}
  {/if}
</SettingGroup>

{#if !secretsStore.unavailable}
  <SecretsBackupSettings bind:restoreOpen />
{/if}

<style>
  .how { margin-top: 6px; }
  .how summary { cursor: pointer; color: var(--text-muted); }
  .how p { margin: 6px 0 0; }
  .name-line { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
  .var { font-size: 0.92em; }
  .var.alias { color: var(--text-muted); }
  .waiting { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
  .chips { display: flex; flex-wrap: wrap; gap: 4px; }
  .editor-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(15rem, 1fr)); gap: 0 18px; }
  .value-line { display: flex; gap: 6px; align-items: center; flex-wrap: wrap; }
  .value-line :global(.sk-input) { flex: 1; min-width: 10rem; }
  /* Only there to catch a paste; the editor's own layout sees its children. */
  .secret-editor { display: contents; }
  .value-block {
    padding: 10px 12px 2px;
    margin-bottom: 12px;
    border: 1px solid var(--border);
    border-radius: 6px;
    background-color: color-mix(in srgb, var(--accent) 5%, transparent);
  }
  .stored {
    flex: 1;
    min-width: 10rem;
    display: flex;
    align-items: center;
    gap: 10px;
    font-size: 0.9em;
    color: var(--text-muted);
  }
  .stored .dots { font-family: var(--font-mono, monospace); letter-spacing: 2px; color: var(--text-primary); }
  .replace { flex-shrink: 0; }
  .scopes { display: flex; flex-direction: column; gap: 4px; }
  .check { display: flex; align-items: center; gap: 8px; font-size: 0.9em; cursor: pointer; }
  .check input { accent-color: var(--accent); }
  .check.covered { opacity: 0.75; }
  .check.host { padding-left: 22px; }
  .add-host { display: flex; gap: 6px; padding-left: 22px; margin-top: 4px; }
  .orphan { margin-top: 8px; }
</style>
