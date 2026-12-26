<!-- "Start when I sign in": Windows' own per-user list. The backend reads and writes it; nothing shows where it isn't offered. -->
<script lang="ts">
  import { onMount } from 'svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import SettingGroup from './kit/SettingGroup.svelte';
  import SettingRow from './kit/SettingRow.svelte';
  import Switch from './kit/Switch.svelte';

  interface Status { offered: boolean; on: boolean; heldBack?: string | null }

  let status = $state<Status | null>(null);
  let error = $state<string | null>(null);

  onMount(async () => {
    const out = await tryRequest<Status>('signin:status', {});
    if (out.ok) status = out.value;
  });

  async function set(on: boolean) {
    const out = await tryRequest<Status>('signin:set', { on });
    error = out.ok ? null : out.error.message;
    if (out.ok) status = out.value;
  }
</script>

{#if status?.offered}
  <SettingGroup title="Windows">
    <SettingRow
      label="Start when I sign in"
      description="Opens BeagleTerm with your desktops after you sign in to Windows."
      modified={status.on}
      onReset={() => set(false)}
      defaultText="Off"
    >
      {#snippet control({ labelId, describedBy })}
        <Switch checked={status!.on} labelledBy={labelId} {describedBy} onChange={set} />
      {/snippet}
      {#snippet footer()}
        {#if error}<div class="sk-error" role="alert">{error}</div>
        {:else if status!.heldBack}<div class="sk-error" role="status">{status!.heldBack}</div>{/if}
      {/snippet}
    </SettingRow>
  </SettingGroup>
{/if}
