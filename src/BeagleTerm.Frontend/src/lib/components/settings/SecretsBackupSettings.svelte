<script lang="ts">
  /**
   * Settings › Secrets › Backups (docs/design/secrets/SPEC.md §4.4, §4.5): the recovery key, the backup
   * folder and its state, the command run after each backup, and restoring a backup. The daemon decides
   * everything; this page says it plainly — a failure is a warning here, never silent.
   */
  import When from '$lib/components/When.svelte';
  import { dateText, full } from '$lib/utils/formats.svelte';
  import { onMount } from 'svelte';
  import {
    secretBackupStore,
    lastPassCsv,
    lastGroupOf,
    ago,
    defaultChoices,
    restoreCount,
    hookStatusLine,
    backupStatusLine,
    type RestorePreview,
    type Choice,
    type RestoreOutcome,
  } from '$lib/stores/secret-backup.svelte';
  import { secretsStore } from '$lib/stores/secrets.svelte';
  import { pickLocalPaths } from '$lib/utils/pick-local-paths';
  import SettingGroup from './kit/SettingGroup.svelte';
  import Field from './kit/Field.svelte';
  import TagListInput from './kit/TagListInput.svelte';

  interface Props {
    /** Open the restore panel at once (the vault is empty: "moving from another computer?"). */
    restoreOpen?: boolean;
  }
  let { restoreOpen = $bindable(false) }: Props = $props();

  const st = $derived(secretBackupStore.status);
  let now = $state(Date.now());

  // --- Recovery key setup ---------------------------------------------------------------------
  /** The key on screen: only while the setup dialog is open, dropped the moment it closes. */
  let pending = $state<{ id: string; key: string; replaces: boolean } | null>(null);
  let confirmText = $state('');
  let recoveryError = $state<string | null>(null);
  let copied = $state(false);
  let askReplace = $state(false);

  async function startRecovery() {
    askReplace = false;
    recoveryError = null;
    const r = await secretBackupStore.createRecovery();
    if (!r.ok) {
      recoveryError = r.error;
      return;
    }
    pending = { id: r.value.pendingId, key: r.value.recoveryKey, replaces: r.value.replaces };
    confirmText = '';
    copied = false;
  }

  async function confirmRecovery() {
    if (!pending) return;
    const r = await secretBackupStore.confirmRecovery(pending.id, confirmText);
    if (!r.ok) {
      recoveryError = r.error;
      return;
    }
    pending = null;
    confirmText = '';
    recoveryError = null;
  }

  async function cancelRecovery() {
    if (pending) await secretBackupStore.cancelRecovery(pending.id);
    pending = null;
    confirmText = '';
    recoveryError = null;
  }

  async function copyKey() {
    if (!pending) return;
    try {
      await navigator.clipboard.writeText(pending.key);
      copied = true;
    } catch {
      recoveryError = 'Could not copy; select the key and copy it yourself.';
    }
  }

  function downloadCsv() {
    if (!pending) return;
    const csv = lastPassCsv(pending.key, { machine: st?.machine ?? 'this computer' });
    const url = URL.createObjectURL(new Blob([csv], { type: 'text/csv' }));
    const a = document.createElement('a');
    a.href = url;
    a.download = 'beagleterm-recovery-key-lastpass.csv';
    a.click();
    setTimeout(() => URL.revokeObjectURL(url), 10_000);
  }

  // --- Folder --------------------------------------------------------------------------------
  let folderDraft = $state('');
  let folderEdited = $state(false);
  let folderMessage = $state<string | null>(null);
  $effect(() => {
    if (!folderEdited) folderDraft = st?.folder ?? '';
  });

  async function browseFolder() {
    const r = await pickLocalPaths('folders', 'Choose the folder for secrets backups');
    if (r.ok && r.paths[0]) {
      folderDraft = r.paths[0];
      folderEdited = true;
    } else if (!r.ok) folderMessage = `${r.error}. Type the folder's full path instead.`;
  }

  async function saveFolder() {
    folderMessage = null;
    const r = await secretBackupStore.configure(folderDraft.trim() || null);
    if (r.ok) {
      folderEdited = false;
      if (r.value.result && !r.value.result.ok) folderMessage = r.value.result.message;
    }
  }

  async function backupNow() {
    folderMessage = null;
    const r = await secretBackupStore.backupNow();
    if (r.ok && r.value.result && !r.value.result.ok) folderMessage = r.value.result.message;
  }

  // --- Hook ----------------------------------------------------------------------------------
  let hookCommand = $state('');
  let hookSecrets = $state<string[]>([]);
  let hookSecretText = $state('');
  let hookMinutes = $state(5);
  let hookEdited = $state(false);
  let hookMessage = $state<string | null>(null);
  let hookLog = $state<string | null>(null);
  $effect(() => {
    if (hookEdited) return;
    hookCommand = st?.hook?.command ?? '';
    hookSecrets = [...(st?.hook?.secrets ?? [])];
    hookMinutes = Math.max(1, Math.round((st?.hook?.timeoutSeconds ?? 300) / 60));
  });
  const knownSecretNames = $derived(new Set(secretsStore.secrets.map((s) => s.name)));
  const unknownHookSecrets = $derived(hookSecrets.filter((n) => !knownSecretNames.has(n)));

  async function saveHook() {
    hookMessage = null;
    const secrets = [...hookSecrets, ...hookSecretText.split(/[\s,]+/).filter(Boolean)];
    const r = await secretBackupStore.setHook(hookCommand, [...new Set(secrets)], Math.round(hookMinutes * 60));
    if (r.ok) {
      hookEdited = false;
      hookSecretText = '';
    }
  }

  async function clearHook() {
    hookMessage = null;
    hookLog = null;
    const r = await secretBackupStore.clearHook();
    if (r.ok) hookEdited = false;
  }

  async function testHook() {
    hookMessage = 'Running…';
    const r = await secretBackupStore.testHook();
    hookMessage = r.ok ? (r.value.run.ok ? 'The command ran and exited 0.' : `The command failed: ${r.value.run.message}.`) : null;
  }

  async function viewLog() {
    const r = await secretBackupStore.hookLog();
    hookLog = r.ok ? (r.value.log || '(the log is empty)') : r.error;
  }

  // --- Restore -------------------------------------------------------------------------------
  let restorePath = $state('');
  let restoreKey = $state('');
  let preview = $state<RestorePreview | null>(null);
  let choices = $state<Record<string, Choice>>({});
  let restoreError = $state<string | null>(null);
  let restored = $state<RestoreOutcome | null>(null);

  async function browseBackup() {
    const r = await pickLocalPaths('files', 'Choose a BeagleTerm secrets backup (.btbackup)');
    if (r.ok && r.paths[0]) restorePath = r.paths[0];
    else if (!r.ok) restoreError = `${r.error}. Type the file's full path instead.`;
  }

  async function checkBackup() {
    restoreError = null;
    restored = null;
    preview = null;
    const r = await secretBackupStore.inspect(restorePath.trim(), restoreKey);
    if (!r.ok) {
      restoreError = r.error;
      return;
    }
    preview = r.value;
    choices = defaultChoices(r.value);
  }

  async function doRestore() {
    if (!preview) return;
    restoreError = null;
    const r = await secretBackupStore.restore(restorePath.trim(), restoreKey, choices);
    if (!r.ok) {
      restoreError = r.error;
      return;
    }
    restored = r.value;
    preview = null;
    restoreKey = '';
    await secretsStore.refresh();
  }

  function closeRestore() {
    restoreOpen = false;
    preview = null;
    restoreKey = '';
    restoreError = null;
  }

  const statusLabel: Record<string, string> = { new: 'new', same: 'already here, identical', unknown: '' };
  const recoveryText: Record<string, string> = {
    adopted: 'This computer now uses the recovery key you entered, so its backups open with the same key.',
    same: '',
    kept: 'This computer keeps its own recovery key; its backups need that one, not the key you entered.',
    'not-adopted': 'The recovery key could not be saved on this computer: set one up below so backups continue.',
  };

  const backupLine = $derived(backupStatusLine(st, now));
  const hookLine = $derived(hookStatusLine(st?.hookState, now));

  onMount(() => {
    void secretBackupStore.refresh();
    const t = setInterval(() => (now = Date.now()), 30_000);
    return () => {
      clearInterval(t);
      if (pending) void secretBackupStore.cancelRecovery(pending.id);
    };
  });
</script>

{#snippet intro()}
  An encrypted copy of your secrets, written to a folder you choose (OneDrive, a NAS) after every change and at
  least daily. Restore it on any computer with the file and your recovery key; neither is any use without the other.
{/snippet}

<SettingGroup title="Recovery and backups" description={intro}>
  <div class="block" data-testid="recovery-block">
    <h4>Recovery key</h4>
    {#if pending}
      <div class="key-panel" role="group" aria-label="Your new recovery key">
        <p>Save this key in your password manager now. <strong>It is never shown again</strong>, and BeagleTerm does not keep it.</p>
        <output class="key mono" data-testid="recovery-key">{pending.key}</output>
        <div class="row">
          <button type="button" class="sk-btn" onclick={copyKey}>{copied ? 'Copied' : 'Copy'}</button>
          <button type="button" class="sk-btn" onclick={downloadCsv} data-testid="recovery-csv">Download as LastPass import CSV</button>
        </div>
        {#if pending.replaces}
          <div class="sk-warn">Backups written from now on need this new key. Backups already in the folder still need your OLD key
            {st?.recovery ? `(Key ${st.recovery.shortId})` : ''} until they are pruned: keep both.</div>
        {/if}
        <p class="sk-hint">If your after-backup command uploads with cloud keys stored here, save those next to this key too: a
          restore on a new computer needs them before this vault exists.</p>
        <Field label="Type the key's last group to confirm you saved it" error={recoveryError}>
          {#snippet children({ id, describedBy, invalid })}
            <div class="row">
              <input {id} class="sk-input mono short" bind:value={confirmText} maxlength="9" autocomplete="off" spellcheck="false"
                placeholder={'•'.repeat(lastGroupOf(pending!.key).length)} aria-describedby={describedBy} aria-invalid={invalid}
                data-testid="recovery-confirm-input"
                onkeydown={(e) => { if (e.key === 'Enter') { e.preventDefault(); void confirmRecovery(); } }} />
              <button type="button" class="sk-btn sk-btn-primary" onclick={confirmRecovery} disabled={!confirmText.trim()}
                data-testid="recovery-confirm">I saved it</button>
              <button type="button" class="sk-btn sk-btn-quiet" onclick={cancelRecovery}>Cancel</button>
            </div>
          {/snippet}
        </Field>
      </div>
    {:else if st?.recovery}
      <p data-testid="recovery-status">Set: <strong>Key {st.recovery.shortId}</strong>, made {dateText(new Date(st.recovery.createdAt).getTime())}.
        It opens this computer's backups anywhere.</p>
      {#if askReplace}
        <div class="sk-warn">A new key replaces this one for backups written from now on. Backups already in the folder still need
          Key {st.recovery.shortId} until they are pruned, so keep the old key too.
          <div class="row">
            <button type="button" class="sk-btn sk-btn-primary" onclick={startRecovery} data-testid="recovery-replace-confirm">Make a new key</button>
            <button type="button" class="sk-btn sk-btn-quiet" onclick={() => (askReplace = false)}>Keep the current key</button>
          </div>
        </div>
      {:else}
        <button type="button" class="sk-btn" onclick={() => (askReplace = true)} data-testid="recovery-replace">Make a new recovery key…</button>
      {/if}
    {:else}
      <div class="sk-warn" data-testid="recovery-missing">No recovery key is set, so no backup can be written. A recovery key is
        256 random bits you keep in a password manager; with it and a backup file you can restore on any computer.</div>
      <button type="button" class="sk-btn sk-btn-primary" onclick={startRecovery} data-testid="recovery-setup">Set up recovery key</button>
    {/if}
    {#if recoveryError && !pending}<div class="sk-error" role="alert">{recoveryError}</div>{/if}
  </div>

  <div class="block" data-testid="backup-block">
    <h4>Backup folder</h4>
    <Field label="Folder" hint="A folder that syncs elsewhere (OneDrive, Dropbox, a NAS). It is never created for you: if it vanishes, backups fail loudly.">
      {#snippet children({ id, describedBy })}
        <div class="row">
          <input {id} class="sk-input mono grow" bind:value={folderDraft} oninput={() => (folderEdited = true)}
            placeholder="C:\Users\you\OneDrive\BeagleTerm backups" spellcheck="false" aria-describedby={describedBy}
            data-testid="backup-folder" />
          <button type="button" class="sk-btn" onclick={browseFolder}>Browse…</button>
          <button type="button" class="sk-btn sk-btn-primary" onclick={saveFolder} disabled={secretBackupStore.busy || !folderEdited}
            data-testid="backup-folder-save">Save</button>
        </div>
      {/snippet}
    </Field>
    {#if backupLine}
      <div class={backupLine.warn ? 'sk-warn' : 'sk-hint'} data-testid="backup-status" role={backupLine.warn ? 'alert' : undefined}>{backupLine.text}</div>
    {/if}
    {#if folderMessage}<div class="sk-warn" role="alert">{folderMessage}</div>{/if}
    {#if st?.folder}
      <div class="row">
        <button type="button" class="sk-btn" onclick={backupNow} disabled={secretBackupStore.busy} data-testid="backup-now">Back up now</button>
        <span class="sk-hint">Keeps the newest {st.keep?.newest ?? 10}, plus one a week for {st.keep?.weeks ?? 8} weeks.</span>
      </div>
    {/if}
  </div>

  <div class="block" data-testid="hook-block">
    <h4>After each backup, run</h4>
    <p class="sk-hint">A command run after every verified backup, for example to upload it to a cloud bucket. It gets the backup's
      path in <code>BEAGLE_BACKUP_FILE</code> (and <code>_SHA256</code>, <code>_REASON</code>, …) and only ever sees the
      <strong>encrypted</strong> file. It runs as you, on this computer: {navigator.platform.startsWith('Win') ? 'through pwsh' : 'through /bin/sh'},
      in the backup folder.</p>
    <Field label="Command" optional>
      {#snippet children({ id, describedBy })}
        <input {id} class="sk-input mono" bind:value={hookCommand} oninput={() => (hookEdited = true)} spellcheck="false"
          placeholder="~/bin/upload-backup.sh" aria-describedby={describedBy} data-testid="hook-command" />
      {/snippet}
    </Field>
    <div class="row wrap">
      <Field label="Secrets it may use" optional hint="Set in its environment, and no others. Their scope must include This computer.">
        {#snippet children({ id, describedBy, invalid })}
          <TagListInput bind:values={hookSecrets} bind:pending={hookSecretText} {id} {describedBy} {invalid} noun="secret" max={32}
            placeholder="B2_APPLICATION_KEY" />
        {/snippet}
      </Field>
      <Field label="Time limit (minutes)">
        {#snippet children({ id, describedBy })}
          <input {id} class="sk-input short" type="number" min="1" max="60" bind:value={hookMinutes} oninput={() => (hookEdited = true)}
            aria-describedby={describedBy} />
        {/snippet}
      </Field>
    </div>
    {#if unknownHookSecrets.length > 0}
      <div class="sk-warn">Not in this vault: {unknownHookSecrets.join(', ')}. The command will not run until they are.</div>
    {/if}
    {#if hookSecrets.length > 0}
      <div class="sk-hint">These keys are in this vault, which a restore must open first: keep a copy of them next to your recovery
        key, or a new computer cannot fetch its backup.</div>
    {/if}
    <div class="row">
      <button type="button" class="sk-btn sk-btn-primary" onclick={saveHook}
        disabled={secretBackupStore.busy || !hookCommand.trim() || (!hookEdited && hookSecretText === '')} data-testid="hook-save">Save</button>
      {#if st?.hook}
        <button type="button" class="sk-btn" onclick={testHook} disabled={secretBackupStore.busy || !st.lastFile} data-testid="hook-test"
          title={st.lastFile ? 'Run it now against the newest backup' : 'Back up first'}>Test hook</button>
        <button type="button" class="sk-btn sk-btn-quiet" onclick={clearHook} disabled={secretBackupStore.busy}>Remove</button>
      {/if}
    </div>
    {#if st?.hook}
      <div class="sk-hint">Runs: <code class="command" data-testid="hook-current">{st.hook.command}</code>
        {#if st.hook.secrets.length}with {st.hook.secrets.join(', ')}{/if}</div>
    {/if}
    {#if hookLine}
      <div class="row">
        <div class={hookLine.warn ? 'sk-warn' : 'sk-hint'} data-testid="hook-status">{hookLine.text}</div>
        <button type="button" class="sk-btn sk-btn-quiet" onclick={viewLog} data-testid="hook-view-log">View log</button>
      </div>
    {/if}
    {#if hookMessage}<div class="sk-hint" data-testid="hook-message">{hookMessage}</div>{/if}
    {#if hookLog !== null}
      <pre class="log" data-testid="hook-log">{hookLog}</pre>
    {/if}
  </div>

  <div class="block" data-testid="restore-block">
    <h4>Restore</h4>
    {#if !restoreOpen}
      <button type="button" class="sk-btn" onclick={() => (restoreOpen = true)} data-testid="restore-open">Restore from backup…</button>
    {:else}
      <Field label="Backup file">
        {#snippet children({ id, describedBy })}
          <div class="row">
            <input {id} class="sk-input mono grow" bind:value={restorePath} spellcheck="false" aria-describedby={describedBy}
              placeholder="…\beagleterm-secrets-default-PC-20261211-090000Z.btbackup" data-testid="restore-path" />
            <button type="button" class="sk-btn" onclick={browseBackup}>Browse…</button>
          </div>
        {/snippet}
      </Field>
      <Field label="Recovery key" hint="Dashes and case do not matter. A typo is caught before anything is opened.">
        {#snippet children({ id, describedBy })}
          <input {id} class="sk-input mono" bind:value={restoreKey} autocomplete="off" spellcheck="false" aria-describedby={describedBy}
            placeholder="XXXXXXX-XXXXXXX-…" data-testid="restore-key" />
        {/snippet}
      </Field>
      <div class="row">
        <button type="button" class="sk-btn sk-btn-primary" onclick={checkBackup} disabled={!restorePath.trim() || !restoreKey.trim()}
          data-testid="restore-check">Open backup</button>
        <button type="button" class="sk-btn sk-btn-quiet" onclick={closeRestore}>Cancel</button>
      </div>
      {#if restoreError}<div class="sk-error" role="alert" data-testid="restore-error">{restoreError}</div>{/if}
      {#if preview}
        <p data-testid="restore-from">From {preview.from.machine} ({preview.from.instance}), written {full(new Date(preview.from.createdAt).getTime())}:
          {preview.secrets.length} secret{preview.secrets.length === 1 ? '' : 's'}.</p>
        <ul class="restore-list">
          {#each preview.secrets as s (s.name)}
            <li data-testid="restore-item">
              <code>{s.name}</code>
              {#if s.status === 'conflict'}
                <span class="sk-badge warn">differs from this computer's</span>
                <span class="choice" role="radiogroup" aria-label="Which {s.name} to keep">
                  <label><input type="radio" name="c-{s.name}" checked={choices[s.name] === 'backup'} onchange={() => (choices[s.name] = 'backup')} />
                    the backup's (changed <When at={s.backupUpdatedAt}>{ago(s.backupUpdatedAt, now)}</When>{s.newer === 'backup' ? ', newer' : ''})</label>
                  <label><input type="radio" name="c-{s.name}" checked={choices[s.name] === 'local'} onchange={() => (choices[s.name] = 'local')} />
                    this computer's (changed <When at={s.localUpdatedAt}>{ago(s.localUpdatedAt, now)}</When>{s.newer === 'local' ? ', newer' : ''})</label>
                </span>
              {:else if statusLabel[s.status]}
                <span class="sk-badge">{statusLabel[s.status]}</span>
              {/if}
            </li>
          {/each}
        </ul>
        <div class="row">
          <button type="button" class="sk-btn sk-btn-primary" onclick={doRestore} data-testid="restore-confirm">
            Restore {restoreCount(preview, choices)} secret{restoreCount(preview, choices) === 1 ? '' : 's'}</button>
          <span class="sk-hint">Nothing here is deleted; secrets not in the backup stay as they are.</span>
        </div>
      {/if}
      {#if restored}
        <div class="sk-hint" data-testid="restore-done" role="status">
          Restored: {restored.added.length} added, {restored.replaced.length} replaced{restored.keptLocal.length ? `, ${restored.keptLocal.length} kept as they were` : ''}.
          {recoveryText[restored.recovery] ?? ''}
        </div>
      {/if}
    {/if}
  </div>

  {#if secretBackupStore.error}<div class="sk-error" role="alert">{secretBackupStore.error}</div>{/if}
</SettingGroup>

<style>
  .block { margin-bottom: 18px; }
  .block h4 { margin: 0 0 6px; font-size: 0.95em; }
  .block p { margin: 4px 0 8px; }
  .row { display: flex; gap: 6px; align-items: center; flex-wrap: wrap; margin-top: 6px; }
  .row.wrap { align-items: flex-start; gap: 0 18px; }
  .grow { flex: 1; min-width: 14rem; }
  .short { width: 8rem; }
  .mono { font-family: var(--font-mono, monospace); }
  .key-panel {
    padding: 10px 12px;
    border: 1px solid var(--border);
    border-radius: 6px;
    background-color: color-mix(in srgb, var(--accent) 5%, transparent);
  }
  .key {
    display: block;
    padding: 8px 10px;
    font-size: 1.05em;
    letter-spacing: 0.04em;
    word-break: break-all;
    user-select: all;
    border-radius: 4px;
    background-color: var(--bg-secondary, transparent);
  }
  .command { white-space: pre-wrap; word-break: break-all; }
  .log {
    max-height: 18rem;
    overflow: auto;
    padding: 8px;
    font-size: 0.85em;
    white-space: pre-wrap;
    border: 1px solid var(--border);
    border-radius: 4px;
  }
  .restore-list { list-style: none; padding: 0; margin: 6px 0; display: flex; flex-direction: column; gap: 6px; }
  .choice { display: inline-flex; gap: 12px; flex-wrap: wrap; font-size: 0.9em; }
  .choice input { accent-color: var(--accent); }
</style>
