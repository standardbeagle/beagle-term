<script lang="ts">
  import { full } from '$lib/utils/formats.svelte';
  import { onMount } from 'svelte';
  import { settingsStore } from '$lib/stores/settings.svelte';
  import { telemetryStore, type TelemetryLogEntry } from '$lib/stores/telemetry.svelte';
  import { feedbackDialog } from '$lib/stores/feedback-dialog.svelte';
  import TelemetryFieldList from '../TelemetryFieldList.svelte';
  import type { ClipboardPolicy } from '$lib/utils/osc52';
  import SettingGroup from './kit/SettingGroup.svelte';
  import SettingRow from './kit/SettingRow.svelte';
  import Segmented from './kit/Segmented.svelte';
  import Switch from './kit/Switch.svelte';
  import SavedScreensSetting from './SavedScreensSetting.svelte';

  const choices: { value: ClipboardPolicy; label: string; description: string }[] = [
    { value: 'allow', label: 'Allow', description: 'Answer without asking' },
    { value: 'ask', label: 'Ask', description: 'Show the text and ask each time' },
    { value: 'deny', label: 'Deny', description: 'Refuse' },
  ];
  const label = (v: ClipboardPolicy) => choices.find((c) => c.value === v)?.label ?? v;

  // ---- usage statistics (the backend decides; this shows it and carries the answer) ----
  const tStatus = $derived(telemetryStore.status);
  const disabledWhy = $derived(
    tStatus?.mode !== 'disabled' ? null
      : tStatus.reason === 'env' ? 'Turned off by the BEAGLE_TELEMETRY=off setting on this computer.'
      : tStatus.reason === 'dnt' ? 'Turned off by DO_NOT_TRACK on this computer.'
      : 'Never collected in development, test or CI builds.'
  );
  let preview = $state<string | null>(null);
  let log = $state<TelemetryLogEntry[] | null>(null);
  let tNotice = $state<string | null>(null);
  let confirmingDelete = $state(false);

  onMount(() => { void telemetryStore.refresh(); });

  async function showPreview() {
    if (preview !== null) { preview = null; return; }
    const out = await telemetryStore.preview();
    preview = out.ok ? out.value.json : null;
    if (!out.ok) tNotice = out.error.message;
  }
  async function showLog() {
    if (log !== null) { log = null; return; }
    log = await telemetryStore.log();
  }
  async function deleteData() {
    confirmingDelete = false;
    tNotice = 'Deleting…';
    const out = await telemetryStore.deleteMyData();
    if (!out.ok) { tNotice = out.error.message; return; }
    const r = out.value;
    tNotice = !r.collectorContacted
      ? 'Deleted everything kept on this computer. Nothing had been sent, so the collector holds nothing.'
      : r.failed === 0
        ? `Deleted everything on this computer, and the collector deleted the data of ${r.ids} id${r.ids === 1 ? '' : 's'}.`
        : `Deleted everything on this computer. The collector could not be reached for ${r.failed} id${r.failed === 1 ? '' : 's'}; try again later.`;
    log = null;
  }
  function describe(e: TelemetryLogEntry): string {
    const what = e.kind === 'batch' ? `Summary for ${e.day}` : e.kind === 'delete' ? 'Delete my data' : 'Feedback';
    return `${full(new Date(e.at).getTime())} · ${what} · ${e.outcome}${e.status ? ` (${e.status})` : ''}`;
  }
</script>

{#snippet writeDesc()}
  Programs in a terminal, including ones on a remote machine, can copy text to your clipboard with an escape
  sequence (OSC 52). This is how <code>tmux</code> and <code>vim</code> copy over SSH, so it is allowed by
  default. <strong>Ask</strong> shows you the text first.
{/snippet}
{#snippet readDesc()}
  The same sequence can ask for what you last copied, which could be a password, so it is answered only if you
  say so. <strong>Deny</strong> answers with an empty clipboard.
{/snippet}

<SettingGroup title="Clipboard">
  <SettingRow
    label="Programs setting the clipboard"
    description={writeDesc}
    modified={settingsStore.clipboardWrite !== 'allow'}
    onReset={() => settingsStore.setClipboardWrite('allow')}
    defaultText={label('allow')}
  >
    {#snippet control({ labelId, describedBy })}
      <Segmented options={choices} value={settingsStore.clipboardWrite} labelledBy={labelId} {describedBy}
        onChange={(v) => settingsStore.setClipboardWrite(v)} />
    {/snippet}
  </SettingRow>
  <SettingRow
    label="Programs reading the clipboard"
    description={readDesc}
    modified={settingsStore.clipboardRead !== 'ask'}
    onReset={() => settingsStore.setClipboardRead('ask')}
    defaultText={label('ask')}
  >
    {#snippet control({ labelId, describedBy })}
      <Segmented options={choices} value={settingsStore.clipboardRead} labelledBy={labelId} {describedBy}
        onChange={(v) => settingsStore.setClipboardRead(v)} />
    {/snippet}
  </SettingRow>
</SettingGroup>

<SavedScreensSetting />

{#snippet statsDesc()}
  A small summary once a day: counts and ranges, never what you type or see. See
  <code>docs/privacy/telemetry.md</code> for every field.
  {#if disabledWhy}<strong>{disabledWhy}</strong>{/if}
  {#if tStatus && tStatus.mode !== 'disabled' && !tStatus.collectorLive}
    Nothing is sent yet: the collection service is not running.
  {/if}
{/snippet}

{#if telemetryStore.offered}
<SettingGroup title="Usage statistics">
  <SettingRow
    label="Send usage statistics"
    description={statsDesc}
    modified={tStatus?.mode === 'on'}
    onReset={() => telemetryStore.decide(false)}
    defaultText="Off"
  >
    {#snippet control({ labelId, describedBy })}
      {#if tStatus && tStatus.mode !== 'disabled'}
        <Switch checked={tStatus.mode === 'on'} labelledBy={labelId} {describedBy}
          onChange={(on) => telemetryStore.decide(on)} />
      {:else}
        <span class="muted" id="telemetry-unavailable" aria-describedby={describedBy}>Off</span>
      {/if}
    {/snippet}
  </SettingRow>
  <SettingRow label="What is collected" stacked description={`The same list the "Help improve BeagleTerm?" question shows, and today's summary exactly as it would be sent.`}>
    {#snippet control({ describedBy })}
      <div class="stack">
        <TelemetryFieldList />
        <div class="row">
          <button type="button" class="sk-btn" aria-describedby={describedBy} onclick={showPreview}
            disabled={tStatus?.mode === 'disabled'} data-testid="telemetry-settings-preview">
            {preview === null ? 'See exactly what would be sent' : 'Hide the preview'}</button>
          <button type="button" class="sk-btn" onclick={showLog} data-testid="telemetry-settings-log">
            {log === null ? 'Show what was sent' : 'Hide the log'}</button>
        </div>
        {#if preview !== null}<pre class="tpre">{preview}</pre>{/if}
        {#if log !== null}
          {#if log.length === 0}
            <p class="muted">Nothing has been sent from this computer.</p>
          {:else}
            <ul class="tlog" aria-label="What was sent">
              {#each log as entry, i (i)}
                <li><details><summary>{describe(entry)}</summary><pre class="tpre">{JSON.stringify(entry.payload, null, 2)}</pre></details></li>
              {/each}
            </ul>
          {/if}
        {/if}
      </div>
    {/snippet}
  </SettingRow>
  <SettingRow label="Your data"
    description={tStatus?.installId
      ? `Summaries carry a random id (${tStatus.installId.slice(0, 8)}…), not tied to you; it changes every 90 days. Delete asks the collector to remove everything sent under it and clears what this computer keeps.`
      : 'No id has been made: one is made only after you say yes.'}>
    {#snippet control({ describedBy })}
      <div class="row">
        <button type="button" class="sk-btn" aria-describedby={describedBy} disabled={!tStatus?.installId}
          onclick={() => telemetryStore.resetId()}>Reset id</button>
        {#if confirmingDelete}
          <button type="button" class="sk-btn danger" onclick={deleteData} data-testid="telemetry-delete-confirm">Delete everything</button>
          <button type="button" class="sk-btn" onclick={() => (confirmingDelete = false)}>Cancel</button>
        {:else}
          <button type="button" class="sk-btn" aria-describedby={describedBy} onclick={() => (confirmingDelete = true)}
            data-testid="telemetry-delete">Delete my data…</button>
        {/if}
      </div>
    {/snippet}
    {#snippet footer()}{#if tNotice}<p class="muted" role="status">{tNotice}</p>{/if}{/snippet}
  </SettingRow>
</SettingGroup>
{/if}

<SettingGroup title="Feedback">
  <SettingRow label="Send feedback" description="Tell us what works and what does not. You read the message before it goes anywhere, and pick where it goes.">
    {#snippet control({ describedBy })}
      <button type="button" class="sk-btn" aria-describedby={describedBy} onclick={() => feedbackDialog.show()}>Send feedback…</button>
    {/snippet}
  </SettingRow>
</SettingGroup>

<style>
  .stack { display: flex; flex-direction: column; gap: 8px; }
  .row { display: flex; gap: 8px; flex-wrap: wrap; align-items: center; }
  .muted { color: var(--text-muted); margin: 0; }
  .tpre {
    max-height: 260px; overflow: auto; margin: 0; padding: 8px; font-size: 0.78em;
    border: 1px solid var(--border); border-radius: 4px; white-space: pre;
  }
  .tlog { list-style: none; margin: 0; padding: 0; font-size: 0.85em; }
  .tlog li { padding: 2px 0; }
  .danger { color: var(--tx-error); }
</style>
