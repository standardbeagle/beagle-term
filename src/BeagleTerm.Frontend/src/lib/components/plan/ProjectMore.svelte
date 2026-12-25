<script lang="ts">
  /**
   * What the page's own parts do not tell of a project: its prompts, working trees, times, resources and each check in full. Its hosts are asked for that detail only while this is open.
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
  <section tabindex="-1" aria-labelledby="more-prompts" data-plan-section="more-prompts"><h3 id="more-prompts">Prompts</h3><ProjectPromptsSection project={shown} {now} onFocusTerminal={show} /></section>
  <section tabindex="-1" aria-labelledby="more-checks" data-plan-section="more-checks"><h3 id="more-checks">Each check in full</h3><ProjectChecksSection project={shown} {now} /></section>
  <section tabindex="-1" aria-labelledby="more-folders" data-plan-section="more-folders"><h3 id="more-folders">Folders and branches</h3><ProjectFeaturesSection project={shown} {now} /></section>
  <section tabindex="-1" aria-labelledby="more-time" data-plan-section="more-time"><h3 id="more-time">Time</h3><ProjectTimingSection project={shown} {now} /></section>
  <section tabindex="-1" aria-labelledby="more-resources" data-plan-section="more-resources"><h3 id="more-resources">Resources</h3><ProjectResourcesSection project={shown} /></section>
</div>

<style>
  .more { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(28em, 100%), 1fr)); gap: 20px 32px; margin-top: 10px; }
  section { min-width: 0; }
  h3 { margin: 0 0 4px; font-size: 1em; font-weight: 650; }
  p { margin: 6px 0; color: var(--tx-trouble); overflow-wrap: anywhere; }
</style>
