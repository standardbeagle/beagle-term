<script lang="ts">
  /**
   * Which agent, on which model and with which effort. The host says what each agent takes; one that does not say has no models to
   * choose from. Give it a `.pair` or a form to lay its labels out in.
   */
  import { BACKLOG_AGENTS, type BacklogAgentTakes, type BacklogStart } from '$lib/utils/backlog';
  import { agentName } from '$lib/utils/work-list';

  interface Props {
    value: BacklogStart;
    takes: readonly BacklogAgentTakes[];
    onchange: (v: BacklogStart) => void;
    /** What the agent is for, as its label. */
    label?: string;
    testId: string;
  }
  let { value, takes, onchange, label = 'Agent', testId }: Props = $props();

  const its = $derived(takes.find((t) => t.agent === value.agent));
  /** A name that says the effort leaves nothing to choose. */
  const efforts = $derived(!its || (its.effortInModel && value.model) ? [] : its.efforts);
</script>

<label><span>{label}</span>
  <select class="plan-btn" value={value.agent} data-testid={`${testId}-agent`} onchange={(e) => onchange({ agent: e.currentTarget.value, model: null, effort: null })}>
    {#each BACKLOG_AGENTS as a (a)}<option value={a}>{agentName(a)}</option>{/each}
  </select>
</label>
{#if its && its.models.length > 0}
  <label><span>Model</span>
    <select class="plan-btn" value={value.model ?? ''} data-testid={`${testId}-model`}
      onchange={(e) => { const model = e.currentTarget.value || null; onchange({ ...value, model, effort: model && its.effortInModel ? null : value.effort }); }}>
      <option value="">{agentName(value.agent)}’s own setting</option>
      {#each its.models as m (m)}<option value={m}>{m}</option>{/each}
    </select>
  </label>
{/if}
{#if efforts.length > 0}
  <label><span>Effort</span>
    <select class="plan-btn" value={value.effort ?? ''} data-testid={`${testId}-effort`} onchange={(e) => onchange({ ...value, effort: e.currentTarget.value || null })}>
      <option value="">{agentName(value.agent)}’s own setting</option>
      {#each efforts as x (x)}<option value={x}>{x}</option>{/each}
    </select>
  </label>
{/if}

<style>
  label { display: grid; gap: 3px; min-width: 0; }
  span { font-size: 0.88em; color: var(--text-muted); }
  select { width: 100%; background: var(--surface-base); }
  option { background: var(--surface-overlay); color: var(--text-primary); }
</style>
