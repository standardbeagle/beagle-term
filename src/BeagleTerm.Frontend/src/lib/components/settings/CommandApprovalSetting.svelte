<!--
  Settings > General: whether a host lets Claude run Bash commands without asking, all but those on a blocklist, and the user's own
  entries on it. Each host's session server keeps its own and decides (docs/features/command-approval.md).
-->
<script lang="ts">
  import { onMount } from 'svelte';
  import { commandApproval, type CommandPolicyHost } from '$lib/stores/command-approval.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import SettingGroup from './kit/SettingGroup.svelte';
  import SettingRow from './kit/SettingRow.svelte';
  import Switch from './kit/Switch.svelte';

  /** What the user typed and has not saved, by host: a refresh must not take it away. */
  let drafts = $state<Record<string, string>>({});
  let refused = $state<Record<string, string | null>>({});
  const shown = $derived(commandApproval.hosts.filter((h) => h.result));
  const silent = $derived(commandApproval.hosts.filter((h) => !h.result && h.error));

  onMount(() => commandApproval.start());

  const nameOf = (host: CommandPolicyHost) => (commandApproval.hosts.length > 1 ? `, ${hostLabelOf(host.hostKey, host.label)}` : '');
  const savedText = (host: CommandPolicyHost) => host.result!.own.join('\n');

  async function turn(hostKey: string, on: boolean) {
    refused[hostKey] = await commandApproval.set(hostKey, { on });
  }

  async function save(hostKey: string) {
    const text = drafts[hostKey];
    if (text === undefined) return;
    refused[hostKey] = await commandApproval.set(hostKey, { own: text.split('\n').map((l) => l.trim()).filter(Boolean) });
    // What was typed while it was being saved is a draft still.
    if (!refused[hostKey] && drafts[hostKey] === text) delete drafts[hostKey];
  }
</script>

{#if shown.length > 0}
  <SettingGroup title="Claude's commands" description="Claude asks before it runs many Bash commands. BeagleTerm can answer for you in its terminals: everything runs, except what is on the blocklist. This guards against ordinary mistakes. It is no sandbox: a script can do anything unseen.">
    {#each shown as host (host.hostKey)}
      {@const policy = host.result!}
      {@const refusal = refused[host.hostKey]}
      <SettingRow
        label={`Run Claude's commands without asking${nameOf(host)}`}
        description="For every project opened in a BeagleTerm terminal on this host. What Claude's own settings deny stays denied; where they ask, this answers."
        modified={policy.on}
        onReset={() => void turn(host.hostKey, false)}
        defaultText="Off"
      >
        {#snippet control({ labelId, describedBy })}
          <Switch checked={policy.on} labelledBy={labelId} {describedBy} onChange={(on) => void turn(host.hostKey, on)} />
        {/snippet}
        {#snippet footer()}
          {#if refusal}<div class="sk-error" role="alert">{refusal}</div>{/if}
          {#if policy.problem}<div class="sk-error" role="alert">{policy.problem}</div>{/if}
          <details>
            <summary>What is always on the blocklist</summary>
            <ul>
              {#each policy.builtIn as block (block.what)}
                <li>{block.what}. {block.advice ? `Refused, and Claude is told: ${block.advice}` : 'You are asked.'}</li>
              {/each}
            </ul>
          </details>
        {/snippet}
      </SettingRow>
      {#if policy.on || policy.own.length > 0 || drafts[host.hostKey] !== undefined}
        <SettingRow
          stacked
          label={`Your own blocklist entries${nameOf(host)}`}
          description={'One command on each line, such as "terraform destroy". It also covers the command with other options in between, and * stands for any text. Claude then asks you. To have Claude do something else instead, add => and what to do: "git push origin main => Open a pull request".'}
        >
          {#snippet control({ labelId, describedBy })}
            <textarea class="sk-input" rows="4" spellcheck="false" aria-labelledby={labelId} aria-describedby={describedBy}
              value={drafts[host.hostKey] ?? savedText(host)}
              oninput={(e) => { drafts[host.hostKey] = e.currentTarget.value; }}
              data-testid="command-approval-own" data-host={host.hostKey}></textarea>
          {/snippet}
          {#snippet footer()}
            {#if drafts[host.hostKey] !== undefined && drafts[host.hostKey] !== savedText(host)}
              <button type="button" class="sk-btn" onclick={() => void save(host.hostKey)} data-testid="command-approval-save">Save entries</button>
              <button type="button" class="sk-btn" onclick={() => { delete drafts[host.hostKey]; refused[host.hostKey] = null; }}>Discard changes</button>
            {/if}
          {/snippet}
        </SettingRow>
      {/if}
    {/each}
    {#each silent as host (host.hostKey)}
      <p class="muted">{hostLabelOf(host.hostKey, host.label)}: {host.error}</p>
    {/each}
  </SettingGroup>
{/if}

<style>
  textarea { width: 100%; box-sizing: border-box; font-family: var(--font-mono, monospace); resize: vertical; }
  details { color: var(--text-muted); }
  ul { margin: 0.4rem 0 0; padding-left: 1.2rem; }
  .muted { color: var(--text-muted); margin: 0; }
</style>
