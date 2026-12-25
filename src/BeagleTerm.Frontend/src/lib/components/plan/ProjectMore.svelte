<script lang="ts">
  /**
   * What the earlier project panel told of a project that the page's own parts do not: its prompts, working trees, times,
   * resources and each check in full. Its hosts are asked for that detail only while this is open.
   */
  import { onMount } from 'svelte';
  import { whileVisible } from '$lib/stores/page-visibility.svelte';
  import { planShell } from '$lib/stores/plan-shell';
  import { PROJECT_DETAIL_POLL_MS, projectSummaryStore } from '$lib/stores/project-summary.svelte';
  import type { ProjectView } from '$lib/types/project-summary';
  import { onlyHosts } from '$lib/utils/project-summary';
  import ProjectChecksSection from '../project/ProjectChecksSection.svelte';
  import ProjectFeaturesSection from '../project/ProjectFeaturesSection.svelte';
  import ProjectPromptsSection from '../project/ProjectPromptsSection.svelte';
  import ProjectResourcesSection from '../project/ProjectResourcesSection.svelte';
  import ProjectTimingSection from '../project/ProjectTimingSection.svelte';

  interface Props { /** As the listing has it. */ view: ProjectView; now: number }
  let { view, now }: Props = $props();

  let detailed = $state.raw<ProjectView | null>(null);
  let errors = $state.raw<string[]>([]);
  let refused = $state<string | null>(null);
  let asking = false;
  let gone = false;
  /** Without the part of a host the listing no longer has: what was read of it is not so now. */
  const shown = $derived((detailed && onlyHosts(detailed, view.parts.map((p) => p.hostKey))) ?? view);

  async function read() {
    if (asking) return;
    asking = true;
    try {
      const r = await projectSummaryStore.detail(view);
      if (gone) return;
      errors = r.errors;
      if (r.view) detailed = r.view;
    } finally { asking = false; }
  }

  onMount(() => {
    void read();
    const stop = whileVisible(() => void read(), PROJECT_DETAIL_POLL_MS);
    return () => { gone = true; stop(); };
  });

  function show(processId: string): boolean {
    void planShell.openTerminal(processId).then((why) => { if (!gone) refused = why; });
    return true;
  }
</script>

{#each errors as e (e)}<p role="status">{e}</p>{/each}
{#if refused}<p role="alert">{refused}</p>{/if}
<div class="more">
  <ProjectPromptsSection project={shown} {now} onFocusTerminal={show} />
  <ProjectChecksSection project={shown} {now} />
  <ProjectFeaturesSection project={shown} {now} />
  <ProjectTimingSection project={shown} {now} />
  <ProjectResourcesSection project={shown} />
</div>

<style>
  .more { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(28em, 100%), 1fr)); gap: 20px 32px; margin-top: 10px; }
  .more > :global(*) { min-width: 0; }
  p { margin: 6px 0; color: var(--tx-trouble); overflow-wrap: anywhere; }
</style>
