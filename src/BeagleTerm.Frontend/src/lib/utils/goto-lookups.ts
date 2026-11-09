/**
 * The app's real answers for `buildGotoEntries`: what the daemon says a terminal is doing, whether
 * an interruption holds it, and which host it runs on. One place, so the overlay, the status-bar
 * summary and the jump shortcut can never disagree about a terminal's state.
 */
import { interruptions } from '$lib/stores/interruptions.svelte';
import { processActivity } from '$lib/stores/process-activity.svelte';
import { getConnectionKind, getHostname } from '$lib/utils/source';
import { taskStore } from '$lib/stores/tasks.svelte';
import { branchForCwd, type GotoLookups } from '$lib/utils/goto-entries';

export const gotoLookups: GotoLookups = {
  activity: (key) => processActivity.get(key),
  interruption: (id) => interruptions.forOwner(id),
  host: (p) =>
    getConnectionKind(p.sessionManagerId) !== 'local' ? getHostname(p.sessionManagerId) || undefined : undefined,
  branch: (p, desktopId) => branchForCwd(taskStore.tasksFor(desktopId), p.startCwd ?? p.source?.cwd)
};
