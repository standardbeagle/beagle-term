<script lang="ts">
  /** A project's folder on each of its hosts, with the actions the user has there. */
  import { hostLabelOf } from '$lib/utils/host-name';
  import { projectRootOf } from '$lib/utils/ui-actions';
  import { planShell } from '$lib/stores/plan-shell';
  import type { ProjectView } from '$lib/types/project-summary';

  let { view }: { view: ProjectView | null } = $props();
  const { Actions } = planShell;

  const places = $derived((view?.parts ?? []).flatMap((p) => {
    const path = projectRootOf(p.summary);
    const sessionManagerId = planShell.actionRoute(p.hostKey);
    return path && sessionManagerId ? [{ id: `${p.hostKey} ${path}`, label: hostLabelOf(p.hostKey, p.hostLabel), place: { sessionManagerId, target: 'project' as const, path } }] : [];
  }));
</script>

{#if Actions && places.length > 0}
  <div class="places">{#each places as a (a.id)}<Actions place={a.place} label={`Actions on ${a.label}`} />{/each}</div>
{/if}

<style>
  .places { display: flex; flex-wrap: wrap; gap: 8px 16px; margin-top: 22px; }
</style>
