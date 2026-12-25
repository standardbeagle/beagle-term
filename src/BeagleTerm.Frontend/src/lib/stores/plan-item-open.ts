/** Opens a backlog item that asks something: it is answered in its detail, on the planning page that lists it. */
import type { PlanAttentionItem } from '$lib/utils/project-plan';
import { backlogStore } from './backlog.svelte';
import { planView } from './plan-view.svelte';

/** Null when it opened, else why not. Next days shows the item where it is; from anywhere else its project's page does. */
export function openPlanItem(i: PlanAttentionItem): string | null {
  const id = i.itemId!;
  if (backlogStore.host(i.hostKey) && !backlogStore.itemsOn(i.hostKey).some((x) => x.id === id)) return 'It is not in the backlog any more.';
  if (planView.page === 'days') planView.pick(id);
  else planView.open(i.projectKey === null ? 'days' : 'project', { projectKey: i.projectKey, pieceId: id });
  return null;
}
