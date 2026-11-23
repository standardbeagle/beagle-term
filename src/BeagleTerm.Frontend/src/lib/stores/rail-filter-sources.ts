/**
 * The filter's view of the app (spec v11 §5.2): the Sessions lens's contents, read from the same
 * owners the lens renders from — the rail graph for children and host notes, `hostDesktopsStore`
 * for other hosts' desktops, `desktopStore` for Closed here. Read inside a `$derived`; it writes
 * nothing.
 */
import { desktopStore } from './desktop.svelte';
import { environmentStore } from './environment.svelte';
import { hostDesktopsStore } from './host-desktops.svelte';
import { hostNoteRowKey, railGraph } from './rail.svelte';
import { hostLabelOf, hostNote, hostReconnect, type HostNote } from '$lib/utils/connection-summary';
import type { FilterHostGroup, FilterOpenDesktop, FilterSources } from '$lib/utils/rail-filter';
import type { Desktop } from '$lib/types/desktop';

/** A desktop's branch: the first of its sessions that reports one. */
function branchOf(d: Desktop): string | null {
  for (const p of d.processes) {
    const branch = p.sessionId ? environmentStore.getSessionInfo(p.sessionId)?.gitBranch : undefined;
    if (branch) return branch;
  }
  return null;
}

export function appFilterSources(): FilterSources {
  const graph = railGraph();
  const acts = hostReconnect();
  const open: FilterOpenDesktop[] = desktopStore.desktops.map((d) => {
    const hosts = graph.hostsOf(d.id);
    const notes: { rowKey: string; hostKey: string; note: HostNote }[] = [];
    for (const h of hosts) {
      const note = hostNote(hostLabelOf(h.key, h.label), graph.hostCell(h.key), acts.view(h.key));
      if (note) notes.push({ rowKey: hostNoteRowKey(d.id, h.key), hostKey: h.key, note });
    }
    return {
      id: d.id,
      name: d.name,
      hosts: hosts.map((h) => hostLabelOf(h.key, h.label)),
      branch: branchOf(d),
      aggregate: graph.aggregateOf(d.id),
      nodes: graph.nodesOf(d.id),
      notes
    };
  });

  const openIds = new Set(open.map((d) => d.id));
  const hostGroups: FilterHostGroup[] = Object.values(hostDesktopsStore.listings)
    .filter((l) => l.status !== 'unsupported')
    .map((l) => ({
      key: l.key,
      label: hostLabelOf(l.key, l.label),
      stale: l.stale,
      attachable: !l.stale && l.status === 'ok',
      desktops: l.desktops.filter((d) => !openIds.has(d.id)).map((d) => ({ id: d.id, name: d.name, processCount: d.processCount }))
    }))
    .filter((g) => g.desktops.length > 0)
    .sort((a, b) => a.label.localeCompare(b.label));

  const closed = desktopStore.detachedDesktops.map((d) => ({
    id: d.id,
    name: d.name,
    closeSummary: d.closeSummary ?? null,
    processCount: d.processCount
  }));

  return { open, hostGroups, closed };
}
