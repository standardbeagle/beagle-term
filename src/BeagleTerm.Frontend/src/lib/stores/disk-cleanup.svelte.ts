/** The old transcripts and temporary folders each connected host cleans up (`cleanup:list`). */
import { createHostDutyStore } from './host-duty.svelte';
import type { DiskCleanupHost, DiskCleanupMode, HostDiskCleanup } from '$lib/types/disk-cleanup';

const duty = createHostDutyStore<DiskCleanupHost>('cleanup:list');

/** A host's answer when it cleans up at all. */
export function cleanupOf(host: DiskCleanupHost): HostDiskCleanup | null {
  return host.result?.supported ? (host.result as HostDiskCleanup) : null;
}

export const diskCleanupStore = {
  get hosts() { return duty.hosts; },
  /** What each host that freed any space freed since a moment. */
  freedSince: (from: number): { label: string; bytes: number; byAge: number; countByAge: number }[] => duty.hosts
    .map((h) => {
      const hours = (cleanupOf(h)?.hours ?? []).filter((x) => x.at >= from);
      return { label: h.label, bytes: hours.reduce((sum, x) => sum + x.bytes, 0), byAge: hours.reduce((sum, x) => sum + x.byAge, 0),
        countByAge: hours.reduce((sum, x) => sum + (x.countByAge ?? 0), 0) };
    })
    .filter((h) => h.bytes > 0 || h.countByAge > 0),
  start: duty.start,
  refresh: duty.refresh,
  set: (hostKey: string, change: { mode?: DiskCleanupMode; limit?: number }) => duty.act('cleanup:setting', hostKey, change),
  run: (hostKey: string) => duty.act('cleanup:run', hostKey),
  undo: (hostKey: string, name: string) => duty.act('cleanup:undo', hostKey, { name }),
  resetForTests: duty.resetForTests
};
