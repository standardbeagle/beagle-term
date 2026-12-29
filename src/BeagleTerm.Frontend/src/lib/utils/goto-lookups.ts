/**
 * The app's real answers for `buildGotoEntries`: the rail's nodes, and what the daemon says of each —
 * its agent, its project, its own words. One place, so the overlay, the desktop overview and the
 * status bar's count can never disagree about a terminal.
 */
import { askText } from '$lib/utils/ask-text';
import { hostLabelOf } from '$lib/utils/host-name';
import { agentFace } from '$lib/utils/dock-identity';
import { projectNameOf } from '$lib/utils/rail-projects';
import { branchForCwd, type GotoFacts, type GotoLookups } from '$lib/utils/goto-entries';
import type { RailNode } from '$lib/utils/rail-nodes';
import type { Desktop } from '$lib/types/desktop';
import { processActivity } from '$lib/stores/process-activity.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { taskStore } from '$lib/stores/tasks.svelte';
import { consoleConnecting, consoleMachine, isConsole } from '$lib/stores/console-identity';
import { railGraph } from '$lib/stores/rail.svelte';

function factsOf(node: RailNode, desktop: Desktop): GotoFacts {
  const ownerId = node.kind === 'process' ? node.processId
    : node.kind === 'terminal' || node.kind === 'agent' ? node.ownerProcessId : null;
  const owner = ownerId ? desktop.processes.find((p) => p.id === ownerId) : undefined;
  const ownId = node.kind === 'process' || node.kind === 'terminal' ? node.activityId : null;
  const activity = ownId ? processActivity.get(ownId) : undefined;
  const name = node.kind === 'agent' ? node.provider : activity?.agent;
  // A shell, and a chat opened from one, is where that shell's session is; a terminal says its own place.
  const place = ownId ? processActivity.placeOf(ownId)?.project : undefined;
  const isShell = node.kind === 'agent' || (node.kind === 'process' && !node.tile);
  const repo = isShell && owner?.sessionManagerId
    ? sessionManagerStore.getSessionManager(owner.sessionManagerId)?.repo : undefined;
  const branch = place?.branch
    ?? (node.kind === 'process' ? branchForCwd(taskStore.tasksFor(desktop.id), owner?.startCwd ?? owner?.source?.cwd) : undefined);
  const target = node.kind === 'process' && isConsole(owner) ? consoleMachine(owner!) : undefined;
  return {
    ...(target ? { console: { connecting: consoleConnecting(owner!) } } : {}),
    agent: name ? agentFace(name).label : undefined,
    project: place?.name ?? activity?.project?.name ?? (repo ? projectNameOf(repo) : undefined),
    host: target ? target.label : node.hostKey ? hostLabelOf(node.hostKey, node.hostLabel) : undefined,
    branch: branch ?? (node.kind === 'task' ? node.detail : undefined),
    detail: activity?.status || askText(activity?.evidence) || undefined
  };
}

/** Called in a component's script, never in its markup: the first caller creates the rail's graph. */
export function gotoLookups(): GotoLookups {
  const graph = railGraph();
  return { nodesOf: (id) => graph.nodesOf(id), factsOf };
}
