<script lang="ts">
  /** What the user answered in this project and nobody has taken yet: no agent has read it, and no backlog item carries it. */
  import { posts, type Post } from '$lib/stores/posts.svelte';
  import { noticeHeadline } from '$lib/stores/post-model';
  import { ageText } from '$lib/utils/project-plan';
  import { hostInText, hostLabelOf } from '$lib/utils/host-name';
  import { plural } from '$lib/utils/plan-words';
  import { saidOf, untakenWord } from '$lib/utils/post-answer';
  import { openPostInColumn } from '$lib/utils/post-open';

  interface Props { windowKey: string; now: number; manyHosts?: boolean }
  let { windowKey, now, manyHosts = false }: Props = $props();

  const untaken = $derived(posts.forProject(windowKey).filter((p) => p.untaken));
  const givenAt = (p: Post) => Date.parse(p.answer?.at || p.pressed?.at || '') || null;
</script>

{#if untaken.length > 0}
  <section class="answers" tabindex="-1" aria-labelledby="project-answers" data-testid="project-answers" data-plan-section="project-answers">
    <div class="sec"><h3 id="project-answers">Answers nobody has taken yet</h3><span>{plural(untaken.length, 'answer', 'answers')}</span></div>
    <ul>
      {#each untaken as p (`${p.hostKey} ${p.id}`)}
        {@const said = saidOf(p)}
        {@const at = givenAt(p)}
        <li data-testid="untaken-answer">
          <span><b>{noticeHeadline(p)}</b><small>{said ? `You answered ${said}` : 'You answered'}{at ? `, ${ageText(at, now)}` : ''}{manyHosts ? `, on ${hostInText(hostLabelOf(p.hostKey))}` : ''}. {untakenWord(p)}</small></span>
          <button type="button" class="plan-btn" aria-label={`Show ${noticeHeadline(p)}`} onclick={(e) => openPostInColumn(p, { focus: true, from: e.currentTarget })}>Show it</button>
        </li>
      {/each}
    </ul>
  </section>
{/if}

<style>
  .answers { max-width: 62em; margin-top: 24px; }
  .sec { display: flex; flex-wrap: wrap; align-items: baseline; gap: 0 10px; margin-bottom: 6px; }
  .sec span { font-size: 0.86em; color: var(--text-muted); }
  h3 { margin: 0; font-size: 1em; font-weight: 650; }
  ul { margin: 0; padding: 0; list-style: none; }
  li { display: flex; flex-wrap: wrap; align-items: center; gap: 6px 10px; padding: 6px 0; border-top: 1px solid var(--border); }
  li > span { flex: 1 1 18em; min-width: 0; overflow-wrap: anywhere; }
  small { display: block; font-size: 0.88em; color: var(--text-muted); }
</style>
