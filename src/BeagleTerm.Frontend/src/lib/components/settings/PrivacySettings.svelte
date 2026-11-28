<script lang="ts">
  import { settingsStore } from '$lib/stores/settings.svelte';
  import type { ClipboardPolicy } from '$lib/utils/osc52';
  import SettingGroup from './kit/SettingGroup.svelte';
  import SettingRow from './kit/SettingRow.svelte';
  import Segmented from './kit/Segmented.svelte';

  const choices: { value: ClipboardPolicy; label: string; description: string }[] = [
    { value: 'allow', label: 'Allow', description: 'Answer without asking' },
    { value: 'ask', label: 'Ask', description: 'Show the text and ask each time' },
    { value: 'deny', label: 'Deny', description: 'Refuse' },
  ];
  const label = (v: ClipboardPolicy) => choices.find((c) => c.value === v)?.label ?? v;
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
