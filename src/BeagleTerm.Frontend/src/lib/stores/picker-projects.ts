/** The project registry as `ProjectPicker` takes it, with when the user last chose each project (the daemons' `choices`). */
import { projectRegistry } from './project-registry.svelte';
import type { BacklogChoices } from '$lib/utils/backlog';
import type { PickerProject } from '$lib/utils/project-picker';

export function pickerProjectsOf(hosts: ReadonlyArray<{ hostKey: string; choices?: BacklogChoices }>): PickerProject[] {
  const used = new Map(hosts.flatMap((h) => (h.choices?.projects ?? []).map((c) => [`${h.hostKey}\n${c.project}`, c.at] as const)));
  return projectRegistry.all.map((p) => ({
    hostKey: p.hostKey,
    project: p.daemonKey,
    name: p.name,
    path: p.mainRoot ?? p.folder ?? p.checkouts[0]?.root ?? null,
    pinned: p.pinned,
    usedAt: used.get(`${p.hostKey}\n${p.daemonKey}`) ?? 0,
    lastActive: Date.parse(p.lastActive) || 0,
    offered: p.offered
  }));
}

/** Listed by its host, which does not offer it any more. One the registry has not heard of (its host is away) is kept. */
export const notOffered = (hostKey: string, project: string): boolean =>
  projectRegistry.all.some((p) => p.hostKey === hostKey && p.daemonKey === project && !p.offered);
