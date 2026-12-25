<script lang="ts">
  /** How far a piece of work is: one mark per step, each state a shape of its own, and the state in words beside them. */
  import { stageWords, stepMarks } from '$lib/utils/project-plan';
  import type { WorkStage } from '$lib/types/project-plan';

  interface Props { stage: WorkStage | null; now: number; /** False where the words stand elsewhere. */ words?: boolean }
  let { stage, now, words = true }: Props = $props();

  const steps = $derived(stepMarks(stage));
  const said = $derived(stageWords(stage, now));
</script>

<span class="stage" class:bare={!words}>
  <span class="cells" role="img" aria-label={steps.map((s) => s.words).join(', ')}>
    {#each steps as s (s.id)}<i data-mark={s.mark} title={s.words}></i>{/each}
  </span>
  {#if words}<span class="words" data-tone={said.tone}>{said.text}</span>{/if}
</span>

<style>
  .stage { display: flex; align-items: center; gap: 7px; min-width: 0; font-size: 0.86em; }
  .bare { flex: none; }
  .cells { display: flex; flex: none; align-items: center; gap: 3px; }
  i { box-sizing: border-box; width: 13px; height: 13px; border: 1.5px solid var(--border-strong); border-radius: 2px; }
  [data-mark='done'] { background: var(--text-muted); border-color: var(--text-muted); }
  [data-mark='now'] { border: 3px solid var(--plan-work); }
  [data-mark='you'] { background: var(--plan-need); border-color: var(--plan-need); border-radius: 50%; }
  [data-mark='stopped'] { background: var(--plan-trouble); border: 0; border-radius: 0; clip-path: polygon(50% 0, 100% 100%, 0 100%); }
  [data-mark='still'] { border-color: var(--text-muted); background: linear-gradient(var(--text-muted), var(--text-muted)) center / 7px 3px no-repeat; }
  [data-mark='unknown'] { border-style: dotted; border-color: var(--plan-off); }
  .words { min-width: 0; line-height: 1.2; }
</style>
