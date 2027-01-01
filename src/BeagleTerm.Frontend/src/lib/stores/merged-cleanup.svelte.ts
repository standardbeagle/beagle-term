/** The worktrees and branches each connected host removes once their work is merged (`mergedCleanup:list`). */
import { createHostDutyStore } from './host-duty.svelte';
import type { MergedCleanupHost, MergedCleanupMode } from '$lib/types/merged-cleanup';

const duty = createHostDutyStore<MergedCleanupHost>('mergedCleanup:list');

export const mergedCleanupStore = {
  get hosts() { return duty.hosts; },
  start: duty.start,
  refresh: duty.refresh,
  set: (hostKey: string, change: { mode?: MergedCleanupMode; limit?: number }) => duty.act('mergedCleanup:setting', hostKey, change),
  undo: (hostKey: string, id: string) => duty.act('mergedCleanup:undo', hostKey, { id }),
  resetForTests: duty.resetForTests
};
