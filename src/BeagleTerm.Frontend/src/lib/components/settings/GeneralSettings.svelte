<script lang="ts">
  import { playAttentionChime } from '$lib/utils/attention-sound';
  import { settingsStore, type InputPosition } from '$lib/stores/settings.svelte';
  import { reportDialog } from '$lib/stores/report-dialog.svelte';
  import { browserOpenPagesIn, OPEN_TARGET_CHOICES, type OpenTarget } from '$lib/stores/browser-preferences.svelte';
  import SettingGroup from './kit/SettingGroup.svelte';
  import SettingRow from './kit/SettingRow.svelte';
  import Segmented from './kit/Segmented.svelte';
  import Switch from './kit/Switch.svelte';
  import { AUTO_CONTINUE_KINDS, DEFAULT_TEXT, MAX_TEXT_CHARS } from '$lib/utils/auto-continue';

  interface Props {
    /** Closes Settings (the problem report opens in its place). */
    onClose: () => void;
  }
  let { onClose }: Props = $props();

  const positions: { value: InputPosition; label: string }[] = [
    { value: 'top', label: 'Top' },
    { value: 'bottom', label: 'Bottom' },
  ];
  const openTargets = OPEN_TARGET_CHOICES.map((c) => ({ value: c.value as OpenTarget, label: c.label }));
</script>

{#snippet browserDesc()}
  Where a page opens when a program opens one (<code>$BROWSER</code>, a dev server's <code>--open</code>,
  <code>beaglectl open</code>) or you click a link. The <strong>system browser</strong> has your sign-ins and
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
</SettingGroup>

<SettingGroup title="Agents">
  <SettingRow
    label="Continue after a restart"
    description="When a session daemon restart or a server replace cuts an agent off mid-answer, its resume sends one short prompt so it carries on. Sent once, only when the agent's turn was really cut, and never if you type first."
    modified={!settingsStore.autoContinue.enabled}
    onReset={() => settingsStore.setAutoContinue({ enabled: true })}
    defaultText="On"
  >
    {#snippet control({ labelId, describedBy })}
      <Switch checked={settingsStore.autoContinue.enabled} labelledBy={labelId} {describedBy}
        onChange={(on) => settingsStore.setAutoContinue({ enabled: on })} />
    {/snippet}
  </SettingRow>
  <SettingRow
    label="Text sent"
    description="What the agent is sent when it is continued."
    modified={settingsStore.autoContinue.text !== DEFAULT_TEXT}
    onReset={() => settingsStore.setAutoContinue({ text: DEFAULT_TEXT })}
    defaultText={DEFAULT_TEXT}
  >
    {#snippet control({ labelId, describedBy, controlId })}
      <input id={controlId} type="text" class="sk-input" aria-labelledby={labelId} aria-describedby={describedBy}
        maxlength={MAX_TEXT_CHARS} value={settingsStore.autoContinue.text} disabled={!settingsStore.autoContinue.enabled}
        data-testid="auto-continue-text"
        onchange={(e) => settingsStore.setAutoContinue({ text: (e.currentTarget as HTMLInputElement).value })} />
    {/snippet}
  </SettingRow>
  {#each AUTO_CONTINUE_KINDS as k (k.kind)}
    <SettingRow
      label={k.label}
      description="Continue this kind of agent. A single pane can be turned off from its menu, or from the note shown when it is continued."
      modified={settingsStore.autoContinue.kinds[k.kind] === false}
      onReset={() => settingsStore.setAutoContinue({ kinds: { [k.kind]: true } })}
      defaultText="On"
    >
      {#snippet control({ labelId, describedBy })}
        <Switch checked={settingsStore.autoContinue.kinds[k.kind] ?? true} labelledBy={labelId} {describedBy}
          disabled={!settingsStore.autoContinue.enabled}
          onChange={(on) => settingsStore.setAutoContinue({ kinds: { [k.kind]: on } })} />
      {/snippet}
    </SettingRow>
  {/each}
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
</SettingGroup>
