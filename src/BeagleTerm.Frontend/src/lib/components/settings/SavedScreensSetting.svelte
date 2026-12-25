<!--
  Settings > Privacy: whether the last lines of each terminal are saved, encrypted, for after a restart. One switch for this
  computer and every host: this computer's daemon keeps the choice, and the window tells the hosts it is connected to
  (SavedScreensOnHosts). Also there where this computer saves nothing itself (its system does not protect the key).
-->
<script lang="ts">
  import { onMount } from 'svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import SettingGroup from './kit/SettingGroup.svelte';
  import SettingRow from './kit/SettingRow.svelte';
  import Switch from './kit/Switch.svelte';

  type Answer = { supported?: boolean; on?: boolean; why?: string | null; untilRestart?: boolean; kept?: boolean;
    choice?: { on: boolean } | null; hosts?: { host: string; state: string }[] };
  let answer = $state<Answer | null>(null);
  let notice = $state<string | null>(null);

  const why = $derived(
    !answer?.why ? null
      : answer.why === 'organization' ? 'Turned off by your organization.'
      : answer.why === 'policy-unreadable' ? "Off: your organization's setting can't be read."
      : answer.why === 'no-key' ? "Off: this computer can't open the key that protects the saved lines."
      : "Off: the saved choice can't be read. Set it again."
  );
  /** Where this computer saves nothing itself, the switch still says what the hosts do. */
  const on = $derived(answer?.supported ? answer.on === true : (answer?.choice?.on ?? true));
  const named = (state: string) => (answer?.hosts ?? []).filter((h) => h.state === state).map((h) => h.host).join(', ');
  const waiting = $derived(named('waiting'));
  const differs = $derived(named('differs'));
  const byOrganization = $derived(named('organization'));
  /** Only a choice of the user's own can be changed here. */
  const fixed = $derived(answer?.why === 'organization' || answer?.why === 'policy-unreadable');

  onMount(async () => {
    const out = await tryRequest<Answer>('savedScreens:get', {});
    if (out.ok) answer = out.value;
  });

  async function set(on: boolean) {
    notice = null;
    const out = await tryRequest<Answer>('savedScreens:set', { on });
    if (!out.ok) { notice = 'Not changed. Try again.'; return; }
    answer = out.value;
    if (out.value.kept === false) notice = "This couldn't be saved, so it lasts until BeagleTerm's next restart.";
  }
</script>

{#snippet desc()}
  {#if answer?.supported === false}
  Your WSL and SSH hosts can save the last lines of their terminals, encrypted, to show them again above a terminal that is
  reopened after an update. This computer saves none of its own. A host that isn't connected now is told the next time it connects.
  {:else}
  Shows them again above a terminal that is reopened after an update{answer?.untilRestart ? '' : ' or a restart of your computer'}.
  The last 500 lines are kept on this computer, encrypted{answer?.untilRestart ? ' with a key that is gone when the computer restarts' : ' for your account'}, and deleted when you close the terminal, or a few minutes after you type
  "exit". Turning this off deletes them all. An older BeagleTerm version doesn't delete them, so turn this off before you go
  back to one. This switch also covers your WSL and SSH hosts, which keep their own terminals' lines. A host that isn't connected
  now is told the next time it connects.
  {/if}
  {#if why}<strong>{why}</strong>{/if}
{/snippet}

{#if answer}
<SettingGroup title="Terminals">
  <SettingRow label="Save the last lines of each terminal" description={desc} modified={!on && !why} onReset={() => set(true)} defaultText="On">
    {#snippet control({ labelId, describedBy })}
      {#if fixed}
        <span class="muted" data-testid="saved-screens-fixed" aria-describedby={describedBy}>Off</span>
      {:else}
        <Switch checked={on} labelledBy={labelId} {describedBy} onChange={set} />
      {/if}
    {/snippet}
    {#snippet footer()}{#if notice}<p class="muted" role="status">{notice}</p>{/if}
      {#if waiting}<p class="muted" role="status" data-testid="saved-screens-waiting">Not confirmed yet by {waiting}. BeagleTerm keeps trying.</p>{/if}
      {#if differs}<p class="muted" role="status" data-testid="saved-screens-differs">Changed later from another computer on {differs}. To use your choice there too, turn this off and on again, or on and off.</p>{/if}
      {#if byOrganization}<p class="muted" role="status" data-testid="saved-screens-organization">Turned off by an administrator on {byOrganization}.</p>{/if}{/snippet}
  </SettingRow>
</SettingGroup>
{/if}

<style>
  .muted { color: var(--text-muted); margin: 0; }
</style>
