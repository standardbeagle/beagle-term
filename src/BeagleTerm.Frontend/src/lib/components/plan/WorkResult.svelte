<script lang="ts">
  /** What came of a task that has ended: what it shows for itself, its agent's last words, where it differs from its plan, and its pull requests. */
  import type { Snippet } from 'svelte';
  import { count } from '$lib/utils/formats.svelte';
  import { mergedWords, mergeWork, pullRequestWords } from '$lib/utils/plan-project';
  import { windowKeyOf } from '$lib/utils/rail-projects';
  import { capitalized, plural } from '$lib/utils/plan-words';
  import type { WorkRow } from '$lib/utils/work-list';
  import { planShell } from '$lib/stores/plan-shell';
  import { projectPlanStore } from '$lib/stores/project-plan.svelte';
  import { taskGraphStore } from '$lib/stores/task-graph.svelte';

  interface Props { row: WorkRow; now: number; proof?: Snippet }
  let { row, now, proof }: Props = $props();

  // Its row is kept as long as the detail is open: another task's detail is mounted anew.
  // svelte-ignore state_referenced_locally
  const project = windowKeyOf(row.item.project, row.hostKey);
  $effect(() => projectPlanStore.startWork(project));
  $effect(() => taskGraphStore.start());

  const difference = $derived(taskGraphStore.picture().tasks.find((t) => t.key === row.key)?.difference ?? null);
  const branches = $derived(new Set([row.item.worktree, ...row.item.keptWorktrees].flatMap((w) => (w?.branch ? [w.branch] : []))));
  const github = $derived(mergeWork(projectPlanStore.work(project))?.github ?? null);
  const requests = $derived([
    ...(github?.pullRequests ?? []).filter((p) => !p.fromFork && branches.has(p.branch)).map((p) => ({ number: p.number, title: p.title, words: pullRequestWords(p, now).map((s) => s.text).join(', ') })),
    ...(github?.merged ?? []).filter((m) => !m.fromFork && branches.has(m.branch)).map((m) => ({ number: m.number, title: m.title, words: capitalized(mergedWords(m, now)) }))
  ]);
  const base = $derived(github?.state === 'ok' ? github.url?.replace(/\/$/, '') : undefined);
</script>

{#snippet files(what: string, list: string[], total: number)}
  {#if total > 0}
    <details><summary>{capitalized(plural(total, 'file', 'files'))} {what}</summary>
      <ul>{#each list as f (f)}<li><code>{f}</code></li>{/each}</ul>{#if total > list.length}<small>and {count(total - list.length)} more</small>{/if}
    </details>
  {/if}
{/snippet}

<div data-testid="work-result">
  {@render proof?.()}
  {#if row.item.lastMessage}<h4>What its agent said last</h4><p class="said" data-testid="work-last-message">{row.item.lastMessage}</p>{/if}
  {#if difference}
    <h4>What differs from the plan</h4>
    {#if difference.unplannedTotal + difference.untouchedTotal === 0}<p>Nothing: it changed the files it planned to.</p>{/if}
    {@render files('changed that the plan did not name', difference.unplanned, difference.unplannedTotal)}
    {@render files('planned and not changed', difference.untouched, difference.untouchedTotal)}
  {/if}
  {#if requests.length > 0}
    <h4>{requests.length === 1 ? 'Pull request' : 'Pull requests'}</h4>
    <ul data-testid="work-requests">
      {#each requests as r (r.number)}
        {@const url = base ? `${base}/pull/${r.number}` : null}
        <li>{#if url}<button type="button" class="plan-link" onclick={() => planShell.openWebPage(url)}>#{r.number} {r.title}</button>{:else}#{r.number} {r.title}{/if}<small>{r.words}</small></li>
      {/each}
    </ul>
  {/if}
  {#if !proof && !row.item.lastMessage && !difference && requests.length === 0}<p class="quiet">Nothing is known of what it did: it left no proof, no last words and no pull request.</p>{/if}
</div>

<style>
  h4 { margin: 14px 0 4px; font-size: 1em; font-weight: 650; }
  p { margin: 0 0 8px; line-height: 1.45; overflow-wrap: anywhere; }
  .said { white-space: pre-wrap; max-height: 20em; overflow: auto; }
  ul { margin: 0; padding: 0; list-style: none; overflow-wrap: anywhere; }
  small, .quiet { color: var(--text-muted); font-size: 0.86em; }
  li small { display: block; }
  summary { padding: 3px 0; cursor: pointer; }
  details ul { padding: 2px 0 6px 16px; }
  code { font-family: var(--font-mono); font-size: 0.9em; }
</style>
