<script lang="ts">
  /**
   * An ACP agent's own settings — model, mode, thinking level, approval preset — as the agent
   * reported them (the daemon reads `configOptions`, and the older `modes` / `models` blocks where
   * those are all an agent sends: AcpSessionSettings). Rendered generically: the names are the
   * agent's, so whatever it exposes appears without this component knowing them, and an agent that
   * reports nothing shows nothing.
   *
   * Every change goes out as `acp:setConfigOption` with the value as text; the daemon picks the
   * ACP method the setting came from. What is shown is what the agent reports back, never the value
   * asked for.
   */
  import ProviderModelSelect from './ProviderModelSelect.svelte';
  import { isTwoStageSetting } from '$lib/utils/provider-model';
  import { groupedChoices, type AcpConfigOption } from '$lib/stores/acp-chat-state.svelte';

  interface Props {
    options: AcpConfigOption[];
    /** The CLI on the pipe: namespaces the recent-choices memory (opencode's models are not codex's). */
    agentLabel: string;
    disabled: boolean;
    onchange: (optionId: string, value: string) => void;
  }

  let { options, agentLabel, disabled, onchange }: Props = $props();
</script>

{#each options as opt (opt.id)}
  {#if opt.type === 'boolean'}
    <!-- An on/off setting (codex-acp's fast mode). The agent may send one only because the daemon
         told it at initialize that this client renders them. -->
    <label class="acp-config acp-config-bool" title={opt.description ?? opt.name ?? opt.id} data-testid="acp-setting-{opt.id}">
      <input
        type="checkbox"
        checked={opt.currentValue === 'true'}
        {disabled}
        onchange={(e) => onchange(opt.id, String((e.currentTarget as HTMLInputElement).checked))}
      />
      <span class="acp-config-label">{opt.name ?? opt.id}</span>
    </label>
  {:else if opt.options?.length}
    {#if isTwoStageSetting(opt.options)}
      <!-- provider/model values, or simply too many to scan. History is namespaced by AGENT and
           setting: opencode's models are not codex's, and its model list is not its mode list. -->
      <ProviderModelSelect
        label={opt.name ?? opt.id}
        choices={opt.options}
        value={opt.currentValue ?? ''}
        {disabled}
        historyKey={`acp:${agentLabel || 'default'}/${opt.id}`}
        onselect={(value) => onchange(opt.id, value)}
      />
    {:else}
      <label class="acp-config" title={opt.description ?? opt.name ?? opt.id} data-testid="acp-setting-{opt.id}">
        <span class="acp-config-label">{opt.name ?? opt.id}</span>
        <select
          value={opt.currentValue ?? ''}
          {disabled}
          onchange={(e) => onchange(opt.id, (e.currentTarget as HTMLSelectElement).value)}
        >
          {#each groupedChoices(opt.options) as group (group.name ?? '')}
            {#if group.name}
              <optgroup label={group.name}>
                {#each group.choices as choice (choice.value)}
                  <option value={choice.value} title={choice.description}>{choice.name ?? choice.value}</option>
                {/each}
              </optgroup>
            {:else}
              {#each group.choices as choice (choice.value)}
                <option value={choice.value} title={choice.description}>{choice.name ?? choice.value}</option>
              {/each}
            {/if}
          {/each}
        </select>
      </label>
    {/if}
  {/if}
{/each}

<style>
  .acp-config {
    display: inline-flex;
    align-items: center;
    gap: 0.25rem;
    font-size: 0.75rem;
    color: var(--text-muted);
  }

  .acp-config-label {
    color: var(--text-muted);
  }

  .acp-config select {
    background: var(--bg-tertiary);
    color: var(--text-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 0.1rem 0.2rem;
    font-size: 0.75rem;
    max-width: 12rem;
  }

  .acp-config select:disabled,
  .acp-config-bool input:disabled {
    opacity: 0.5;
  }

  .acp-config-bool {
    cursor: pointer;
  }
</style>
