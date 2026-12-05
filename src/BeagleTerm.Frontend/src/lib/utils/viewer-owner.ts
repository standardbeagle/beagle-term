import type { DesktopProcess } from '$lib/types/desktop';
import { isViewProcess } from '$lib/types/desktop';

/**
 * Whether a viewer may ask for its file yet. A viewer reads through its OWNER's session — the host
 * the file is on, the working directory a relative path means, and the media server's `session`
 * parameter — and asks once, when it mounts. After a reload the owner is a restored process whose
 * session is not up yet (restore binds it on connect), and a viewer mounted then asked with no
 * session: the GUI answered from its local fallback with a media URL its file server refuses
 * ("Missing 'session'"), so the image read "Could not load logo.png". A viewer whose owner is on
 * the desktop and can still connect therefore waits for it; one with no owner, or whose owner is
 * gone or never has a session (an agent chat), asks at once, as before.
 */
export type ViewerOwnerState =
  | { kind: 'ready'; sessionId: string | null }
  | { kind: 'waiting'; ownerName: string };

export function viewerOwnerState(
  processes: readonly Pick<DesktopProcess, 'id' | 'type' | 'name' | 'sessionManagerId'>[] | undefined,
  ownerProcessId: string | null | undefined
): ViewerOwnerState {
  if (!ownerProcessId) return { kind: 'ready', sessionId: null };
  const owner = processes?.find((p) => p.id === ownerProcessId);
  if (!owner || isViewProcess(owner)) return { kind: 'ready', sessionId: null };
  if (owner.sessionManagerId) return { kind: 'ready', sessionId: owner.sessionManagerId };
  return { kind: 'waiting', ownerName: owner.name || 'its terminal' };
}
