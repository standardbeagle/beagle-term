<script lang="ts">
  /**
   * What else goes on in a project, in one line: unread notices, checks and operations. A count leads to its list where this
   * page or the window has one; there is no list of operations. They are not part of "Needs you", which the daemon decides.
   */
  import { countLines, type CountLine } from '$lib/utils/plan-project';
  import { countsWithSharedRead } from '$lib/utils/project-summary';
  import type { ProjectView } from '$lib/types/project-summary';
  import { planShell } from '$lib/stores/plan-shell';

  interface Props {
    view: ProjectView;
    /** Goes to the page's list of checks; absent where it has none. */
    onChecks?: () => void;
  }
  let { view, onChecks }: Props = $props();

  const { openNotices, sharedNotices } = planShell;
  const lines = $derived(countLines(sharedNotices ? countsWithSharedRead(view, sharedNotices) : view.counts));
  const wayTo = (id: CountLine['id']): (() => void) | undefined =>
    id === 'notices' ? openNotices && (() => openNotices(view.key)) : id === 'checks' ? onChecks : undefined;
</script>

{#if lines.length > 0}
  <ul data-testid="project-counts" aria-label="What else goes on">
    {#each lines as l (l.id)}
      {@const go = wayTo(l.id)}
      <li data-tone={l.tone}>{#if go}<button type="button" class="plan-link" onclick={go}>{l.text}</button>{:else}{l.text}{/if}</li>
    {/each}
  </ul>
{/if}

<style>
  ul { display: flex; flex-wrap: wrap; gap: 2px 18px; margin: 0 0 2px; padding: 0; list-style: none; }
</style>
