<script lang="ts">
  /**
   * Which agent, on which model and with which effort. The host says what each agent takes; one that does not say has no models to
   * choose from. Give it a `.pair` or a form to lay its labels out in.
   */
  import { BACKLOG_AGENTS, type BacklogAgentTakes, type BacklogStart } from '$lib/utils/backlog';
  import { agentName } from '$lib/utils/work-list';

  interface Agent { agent: string; name: string; missing?: string | null }
  interface Props {
    value: BacklogStart;
    takes: readonly BacklogAgentTakes[];
    onchange: (v: BacklogStart) => void;
    /** Who is listed; the agents of the backlog without it. One that is missing on the host cannot be chosen. */
    agents?: readonly Agent[];
    /** The agent may be left open: its host picks one. */
    canBeOpen?: boolean;
    disabled?: boolean;
    /** What the agent is for, as its label. */
    label?: string;
    testId: string;
  }
  let { value, takes, onchange, agents = BACKLOG_AGENTS.map((agent) => ({ agent, name: agentName(agent) })), canBeOpen = false, disabled = false, label = 'Agent', testId }: Props = $props();

  const own = $derived(`${agents.find((a) => a.agent === value.agent)?.name ?? agentName(value.agent)}’s own setting`);
  const its = $derived(takes.find((t) => t.agent === value.agent));
  /** A name that says the effort leaves nothing to choose. */
  const efforts = $derived(!its || (its.effortInModel && value.model) ? [] : its.efforts);
</script>

<label><span>{label}</span>
  <select class="plan-btn" {disabled} value={value.agent ?? ''} data-testid={`${testId}-agent`} onchange={(e) => onchange({ agent: e.currentTarget.value || null, model: null, effort: null })}>
    {#if canBeOpen || value.agent === null}<option value="">Unassigned</option>{/if}
    {#each agents as a (a.agent)}<option value={a.agent} disabled={!!a.missing}>{a.name}{a.missing ? ' (not installed)' : ''}</option>{/each}
  </select>
</label>
{#if its && its.models.length > 0}
  <label><span>Model</span>
    <select class="plan-btn" {disabled} value={value.model ?? ''} data-testid={`${testId}-model`}
      onchange={(e) => { const model = e.currentTarget.value || null; onchange({ ...value, model, effort: model && its.effortInModel ? null : value.effort }); }}>
      <option value="">{own}</option>
      {#each its.models as m (m)}<option value={m}>{m}</option>{/each}
    </select>
  </label>
{/if}
{#if efforts.length > 0}
  <label><span>Effort</span>
    <select class="plan-btn" {disabled} value={value.effort ?? ''} data-testid={`${testId}-effort`} onchange={(e) => onchange({ ...value, effort: e.currentTarget.value || null })}>
      <option value="">{own}</option>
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
