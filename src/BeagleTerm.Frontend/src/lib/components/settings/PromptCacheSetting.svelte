<!-- From how large a conversation on a paused agent's answer says what it costs: each host's session server keeps its own. -->
<script lang="ts">
  import { promptCacheThresholds } from '$lib/stores/prompt-cache-window.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { count } from '$lib/utils/formats.svelte';
  import SettingGroup from './kit/SettingGroup.svelte';
  import SettingRow from './kit/SettingRow.svelte';

  const DEFAULT = 100_000;
  let refused = $state<Record<string, string | null>>({});

  async function set(hostKey: string, tokens: number) {
    refused[hostKey] = await promptCacheThresholds.set(hostKey, tokens);
  }
</script>

{#if promptCacheThresholds.all.length > 0}
  <SettingGroup title="Paused agents" description="An agent that rested past its prompt cache reads its whole conversation again at full price when you answer it. A line beside the answer says so.">
    {#each promptCacheThresholds.all as { hostKey, tokens } (hostKey)}
      <SettingRow
        label={promptCacheThresholds.all.length > 1 ? `Say so from this many tokens on, ${hostLabelOf(hostKey)}` : 'Say so from this many tokens on'}
        modified={tokens !== DEFAULT}
        onReset={() => void set(hostKey, DEFAULT)}
        defaultText={count(DEFAULT)}
      >
        {#snippet control({ labelId, describedBy })}
          <input class="sk-input" type="number" min="1000" max="10000000" step="1000" value={tokens} aria-labelledby={labelId} aria-describedby={describedBy}
            onchange={(e) => void set(hostKey, e.currentTarget.valueAsNumber)} data-testid="settings-prompt-cache-tokens" data-host={hostKey} />
        {/snippet}
        {#snippet footer()}
          {#if refused[hostKey]}<div class="sk-error" role="alert">{refused[hostKey]}</div>{/if}
        {/snippet}
      </SettingRow>
    {/each}
  </SettingGroup>
{/if}
