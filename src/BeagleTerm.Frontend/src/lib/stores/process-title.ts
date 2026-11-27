/**
 * A process's display name, resolved against the stores: its host's connection key and label,
 * then the one naming rule (`processDisplayName`). Components call this instead of reading
 * `process.name`, so a tile named after its host follows the host's current name — renames
 * included — on every surface at once.
 */
import type { DesktopProcess } from '$lib/types/desktop';
import { processConnectionKey } from '$lib/stores/connection.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { processDisplayName } from '$lib/utils/process-name';

export function processTitle(p: DesktopProcess): string {
  const key = processConnectionKey(p);
  const sm = p.sessionManagerId ? sessionManagerStore.getSessionManager(p.sessionManagerId) : undefined;
  return processDisplayName(p, { key, label: sm?.hostLabel ?? null });
}
