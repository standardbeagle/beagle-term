<script lang="ts">
  /** What waits for the user in a project, answered in place, and what an agent should pick up. */
  import { count } from '$lib/utils/formats.svelte';
  import { attentionAct, isLeast } from '$lib/utils/plan-overview';
  import { askerOf, asksOnScreen, promptOf } from '$lib/utils/plan-project';
  import type { PlanAttentionItem, PlanProject } from '$lib/utils/project-plan';
  import { capitalized, least } from '$lib/utils/plan-words';
  import { planAccess } from '$lib/stores/plan-access.svelte';
  import { planShell } from '$lib/stores/plan-shell';
  import { projectPlanStore } from '$lib/stores/project-plan.svelte';
  import { projectSummaryStore } from '$lib/stores/project-summary.svelte';
  import type { ProjectView, PromptChoice } from '$lib/types/project-summary';
  import PromptCacheNote from '$lib/components/PromptCacheNote.svelte';
  import PromptChoices from '../../project/PromptChoices.svelte';
  import AttentionList from '../AttentionList.svelte';

  interface Props {
    /** Null: no host lists it as a project, only its terminals are known. */
    project: PlanProject | null;
    view: ProjectView | null;
    needsYou: PlanAttentionItem[];
    total: number;
    forAgents: PlanAttentionItem[];
    now: number;
    manyHosts: boolean;
  }
  let { project, view, needsYou, total, forAgents, now, manyHosts }: Props = $props();

  async function answer(at: { hostKey: string; processId: string }, promptId: string, choice: PromptChoice) {
    const r = await projectSummaryStore.answer(at, promptId, choice);
    void projectSummaryStore.refresh();
    void projectPlanStore.refresh();
    return r;
  }
</script>

{#snippet inPlace(i: PlanAttentionItem)}
  {@const t = askerOf(view, i)}
  {@const prompt = promptOf(view, i)}
  {#if t}
    {@const program = t.agent && t.agent !== i.owner?.name ? t.agent : null}
    {@const where = attentionAct(i).act === 'terminal' ? planShell.whereOpens(t.processId) : null}
    {#if program || t.branch}<p class="asker" data-testid="asked-by">{[program, t.branch && `on branch ${t.branch}`].filter(Boolean).join(', ')}</p>{/if}
    {#if t.root && !prompt?.detail.includes(t.root)}<p class="asker" data-testid="asked-in">Working in {t.root}</p>{/if}
    {#if where}<p class="asker" data-testid="asked-where">{where}</p>{/if}
    <PromptCacheNote record={planShell.promptCache(t.processId)} {now} />
    <!-- Also while the screen is between two questions: it says what came of the press. -->
    {#if asksOnScreen(i)}<PromptChoices {prompt} agent={t.agent} mayNot={planAccess.mayNotAnswer} onAnswer={(id, choice) => answer(t, id, choice)} />{/if}
  {/if}
{/snippet}

<div class="waiting">
  <section tabindex="-1" aria-labelledby="project-needs" data-plan-section="project-needs">
    <div class="plan-sec"><h3 id="project-needs">Needs you</h3>
      <span>{total === 0 ? '0. No question, permission or sign-in waits for you' : count(total)}</span></div>
    {#if needsYou.length > 0}<AttentionList items={needsYou} {total} {now} {manyHosts} forUser under={inPlace} asksNow={(i) => promptOf(view, i)?.question ?? null} inPlace={(i) => promptOf(view, i) !== null && !planAccess.mayNotAnswer} />{/if}
  </section>
  {#if project && forAgents.length > 0}
    <section tabindex="-1" aria-labelledby="project-agents" data-plan-section="project-agents">
      <div class="plan-sec"><h3 id="project-agents">An agent should pick this up</h3><span>{capitalized(least(project.counts.forAgents, isLeast(project, 'forAgents')))}. Nothing for you to do</span></div>
      <AttentionList items={forAgents} total={project.counts.forAgents} atLeast={isLeast(project, 'forAgents')} {now} {manyHosts} />
    </section>
  {/if}
</div>

<style>
  h3 { margin: 0; font-size: 1em; font-weight: 650; }
  .asker { margin: 0; font-size: 0.88em; color: var(--text-muted); overflow-wrap: anywhere; }
  .waiting { max-width: 62em; margin-bottom: 20px; }
  .waiting section + section { margin-top: 14px; }
</style>
