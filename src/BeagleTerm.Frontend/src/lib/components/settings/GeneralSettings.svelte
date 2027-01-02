<script lang="ts">
  import { playAttentionChime } from '$lib/utils/attention-sound';
  import { settingsStore, type InputPosition } from '$lib/stores/settings.svelte';
  import { reportDialog } from '$lib/stores/report-dialog.svelte';
  import { feedbackDialog } from '$lib/stores/feedback-dialog.svelte';
  import { browserOpenPagesIn, OPEN_TARGET_CHOICES, type OpenTarget } from '$lib/stores/browser-preferences.svelte';
  import { browserProfile, browserProfiles, profileLabel } from '$lib/stores/browser-profile.svelte';
  import { browserClipboard } from '$lib/stores/browser-clipboard.svelte';
  import { CLOCK_CHOICES, formatClock, formatLocale, formatTimeZone } from '$lib/stores/viewer-formats.svelte';
  import { full, isLocale, isTimeZone, viewerFormats } from '$lib/utils/formats.svelte';
  import SettingGroup from './kit/SettingGroup.svelte';
  import SettingRow from './kit/SettingRow.svelte';
  import Segmented from './kit/Segmented.svelte';
  import Switch from './kit/Switch.svelte';
  import PromptCacheSetting from './PromptCacheSetting.svelte';
  import CommandApprovalSetting from './CommandApprovalSetting.svelte';
  import SignInStartSetting from './SignInStartSetting.svelte';

  interface Props {
    /** Closes Settings (the problem report opens in its place). */
    onClose: () => void;
  }
  let { onClose }: Props = $props();

  const positions: { value: InputPosition; label: string }[] = [
    { value: 'top', label: 'Top' },
    { value: 'bottom', label: 'Bottom' },
  ];
  const clocks = CLOCK_CHOICES.map((c) => ({ value: c.value, label: c.label }));
  const zones = Intl.supportedValuesOf('timeZone');
  const openedAt = Date.now();
  void browserProfiles.refresh();
  let sitesError = $state<string | null>(null);
  void browserClipboard.refresh().then((ok) => { if (!ok) sitesError = "The sites couldn't be read. Open Settings again."; });
  async function takeBack(site: string) {
    sitesError = (await browserClipboard.remove(site)) ? null : `${site} can still read the clipboard: the change couldn't be saved. Try again.`;
  }
  const openTargets = OPEN_TARGET_CHOICES.map((c) => ({ value: c.value as OpenTarget, label: c.label }));

  // One list, keyed by value: the chosen option stays selected when its profile goes, only its label changes.
  const profileOptions = $derived([
    ...browserProfiles.list.map((p) => ({ value: p.value, label: profileLabel(p) })),
    ...(browserProfile.modified && !browserProfiles.chosen ? [{ value: browserProfile.value, label: 'Not on this computer' }] : []),
  ]);
</script>

{#snippet browserDesc()}
  Where a page opens when a program opens one (<code>$BROWSER</code>, a dev server's <code>--open</code>,
  <code>bctl open</code>) or you click a link. The <strong>system browser</strong> has your sign-ins and
  passkeys; the <strong>BeagleTerm browser</strong> opens a panel on the desktop, with a button to hand the page on.
{/snippet}

<SettingGroup title="Terminal">
  <SettingRow
    label="Command input position"
    description="Place the input field at the top or the bottom of the terminal."
    modified={settingsStore.inputPosition !== 'bottom'}
    onReset={() => settingsStore.setInputPosition('bottom')}
    defaultText="Bottom"
  >
    {#snippet control({ labelId, describedBy })}
      <Segmented options={positions} value={settingsStore.inputPosition} labelledBy={labelId} {describedBy}
        onChange={(v) => settingsStore.setInputPosition(v)} />
    {/snippet}
  </SettingRow>
</SettingGroup>

<SignInStartSetting />

<SettingGroup title="Browser">
  <SettingRow
    label="Open web pages in"
    description={browserDesc}
    modified={browserOpenPagesIn.modified}
    onReset={() => browserOpenPagesIn.reset()}
    defaultText="System browser"
  >
    {#snippet control({ labelId, describedBy })}
      <Segmented options={openTargets} value={browserOpenPagesIn.value as OpenTarget} labelledBy={labelId} {describedBy}
        onChange={(v) => browserOpenPagesIn.set(v)} />
    {/snippet}
  </SettingRow>
  {#if browserProfiles.list.length > 0 || browserProfile.modified}
    <SettingRow
      label="Browser profile"
      description="The browser profile web and sign-in pages open in when they go to your own browser. Also in the leader menu, under browser."
      modified={browserProfile.modified}
      onReset={() => browserProfile.reset()}
      defaultText="System default"
    >
      {#snippet control({ labelId, describedBy })}
        <select class="sk-select" aria-labelledby={labelId} aria-describedby={describedBy} value={browserProfile.value}
          onchange={(e) => browserProfile.set(e.currentTarget.value)} data-testid="settings-browser-profile">
          <option value="">System default</option>
          {#each profileOptions as o (o.value)}<option value={o.value}>{o.label}</option>{/each}
        </select>
      {/snippet}
    </SettingRow>
  {/if}
  <SettingRow
    stacked
    label="Sites that may read the clipboard"
    description="In the BeagleTerm browser, a page's own Paste button works for these. A page that tries asks you in its panel. Copy buttons and Ctrl+V work on every site."
  >
    {#snippet control({ labelId })}
      {#if browserClipboard.sites.length > 0}
        <ul class="sites" aria-labelledby={labelId} data-testid="settings-clipboard-sites">
          {#each browserClipboard.sites as site (site)}
            <li>
              <span>{site}</span>
              <button type="button" class="sk-btn" aria-label={`Remove ${site}`} onclick={() => takeBack(site)}>Remove</button>
            </li>
          {/each}
        </ul>
      {:else if !sitesError}
        <div class="sk-hint" data-testid="settings-clipboard-none">None.</div>
      {/if}
    {/snippet}
    {#snippet footer()}{#if sitesError}<div class="sk-error" role="alert">{sitesError}</div>{/if}{/snippet}
  </SettingRow>
</SettingGroup>

<SettingGroup title="Dates and times" description="Follows your system. Terminals and session servers on other machines are told, so what they write for you reads the same.">
  <SettingRow
    label="Date and number format"
    description="A language and region, such as en-GB or de-DE. Leave empty for the system's."
    modified={formatLocale.modified}
    onReset={() => formatLocale.reset()}
    defaultText="System"
  >
    {#snippet control({ labelId, describedBy })}
      <input class="sk-input" type="text" spellcheck="false" autocomplete="off" maxlength="64" placeholder={viewerFormats().locale}
        value={formatLocale.value} aria-labelledby={labelId} aria-describedby={describedBy}
        aria-invalid={formatLocale.value !== '' && !isLocale(formatLocale.value)}
        onchange={(e) => formatLocale.set(e.currentTarget.value.trim())} data-testid="settings-format-locale" />
    {/snippet}
    {#snippet footer()}
      {#if formatLocale.value !== '' && !isLocale(formatLocale.value)}
        <div class="sk-error" role="alert">Not a known language and region. The system's is used.</div>
      {/if}
    {/snippet}
  </SettingRow>
  <SettingRow
    label="Time zone"
    description="A city's zone, such as Europe/Paris. Leave empty to follow the system, also when you travel."
    modified={formatTimeZone.modified}
    onReset={() => formatTimeZone.reset()}
    defaultText="System"
  >
    {#snippet control({ labelId, describedBy })}
      <input class="sk-input" type="text" spellcheck="false" autocomplete="off" maxlength="64" list="settings-time-zones"
        placeholder={viewerFormats().timeZone} value={formatTimeZone.value} aria-labelledby={labelId} aria-describedby={describedBy}
        aria-invalid={formatTimeZone.value !== '' && !isTimeZone(formatTimeZone.value)}
        onchange={(e) => formatTimeZone.set(e.currentTarget.value.trim())} data-testid="settings-format-zone" />
      <datalist id="settings-time-zones">{#each zones as zone (zone)}<option value={zone}></option>{/each}</datalist>
    {/snippet}
    {#snippet footer()}
      {#if formatTimeZone.value !== '' && !isTimeZone(formatTimeZone.value)}
        <div class="sk-error" role="alert">Not a known time zone. The system's is used.</div>
      {/if}
    {/snippet}
  </SettingRow>
  <SettingRow
    label="Clock"
    modified={formatClock.modified}
    onReset={() => formatClock.reset()}
    defaultText="System"
  >
    {#snippet control({ labelId, describedBy })}
      <Segmented options={clocks} value={formatClock.value} labelledBy={labelId} {describedBy}
        onChange={(v) => formatClock.set(v)} />
    {/snippet}
    {#snippet footer()}
      <div class="sk-hint" data-testid="settings-format-example">For example: {full(openedAt)}</div>
    {/snippet}
  </SettingRow>
</SettingGroup>

<SettingGroup title="Notifications">
  <SettingRow
    label="Sound when something needs you"
    description="A short chime when a terminal or agent starts waiting on you while you are on another tab or window."
    modified={settingsStore.attentionSound}
    onReset={() => settingsStore.setAttentionSound(false)}
    defaultText="Off"
  >
    {#snippet control({ labelId, describedBy })}
      <Switch checked={settingsStore.attentionSound} labelledBy={labelId} {describedBy}
        onChange={(on) => { settingsStore.setAttentionSound(on); if (on) playAttentionChime(); }} />
    {/snippet}
  </SettingRow>
  <SettingRow
    label="Agent diagnostics"
    description="Report how long an agent has been silent while it owes a reply (“No output from the agent for 42s”), to tell thinking from wedged."
    modified={settingsStore.debugDiagnostics}
    onReset={() => settingsStore.setDebugDiagnostics(false)}
    defaultText="Off"
  >
    {#snippet control({ labelId, describedBy })}
      <Switch checked={settingsStore.debugDiagnostics} labelledBy={labelId} {describedBy}
        onChange={(on) => settingsStore.setDebugDiagnostics(on)} />
    {/snippet}
  </SettingRow>
</SettingGroup>

<CommandApprovalSetting />

<PromptCacheSetting />

<SettingGroup title="Help">
  <SettingRow
    label="Problem report"
    description="Build a report of what went wrong, with your user name, paths and tokens hidden by default. Nothing is sent; you can read it and save it as a file."
  >
    {#snippet control({ describedBy })}
      <button type="button" class="sk-btn" aria-describedby={describedBy}
        onclick={() => { onClose(); reportDialog.show(); }}>Report a problem…</button>
    {/snippet}
  </SettingRow>
  <SettingRow
    label="Feedback"
    description="Tell us what works and what does not. You read the whole message first, and choose a GitHub issue or BeagleTerm's feedback service."
  >
    {#snippet control({ describedBy })}
      <button type="button" class="sk-btn" aria-describedby={describedBy}
        onclick={() => { onClose(); feedbackDialog.show(); }} data-testid="settings-send-feedback">Send feedback…</button>
    {/snippet}
  </SettingRow>
</SettingGroup>

<style>
  .sites { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 6px; }
  .sites li { display: flex; align-items: center; justify-content: space-between; gap: 12px; }
  .sites span { min-width: 0; overflow-wrap: anywhere; }
</style>
