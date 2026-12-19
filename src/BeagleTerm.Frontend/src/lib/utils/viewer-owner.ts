import type { DesktopProcess, ProcessSource } from '$lib/types/desktop';
import { isViewProcess } from '$lib/types/desktop';

/**
 * Which session a viewer reads its file through, and whether it may ask yet.
 *
 * A viewer reads through its OWNER's session — the host the file is on, the working directory a
 * relative path means, and the media server's `session` parameter. The durable half of that binding
 * is the owner's PROCESS id (layout-persisted) plus the host it is on (the viewer row's own source),
 * never a session-manager id: those are minted per connect and mean nothing after a reload, a daemon
 * handover or a host reconnect. So the session is re-resolved here every time it is asked for:
 *
 *   - the owner is on a desktop and its session manager is live → read through it;
 *   - the owner is on a desktop but has no live session (not connected yet after a reload, its host
 *     reconnecting, its manager retired by a daemon handover) → wait for it. A viewer that asked
 *     then got "Session '…' is not registered." as its whole content, and kept it for good;
 *   - the owner is gone (closed, or never named) → any live session on the viewer's HOST, which is
 *     the file's host. Never this machine for a remote file: the same path here is another file;
 *   - no host to wait for (a local file, or a row from before viewers recorded one) → this machine,
 *     as before (null: the GUI's local session).
 *
 * Waiting is a quiet state, never an error, and never drops the viewer.
 */
export type ViewerOwnerState =
  | { kind: 'ready'; sessionId: string | null }
  | { kind: 'waiting'; ownerName: string };

/** What the page knows about its session managers and hosts. Reads reactive state in the app. */
export interface ViewerHostLookup {
  /** Whether this page holds `sessionManagerId` as a live, connected session manager. */
  isLive(sessionManagerId: string): boolean;
  /** The connection key of the host a recorded source names; undefined for this machine. */
  hostKeyOf(source: Pick<ProcessSource, 'kind' | 'uri'> | null | undefined): string | undefined;
  /** A live session manager on `hostKey`, if this page has one. */
  liveOn(hostKey: string): string | undefined;
  /** A human name for `hostKey`. */
  hostLabel(hostKey: string): string;
}

export function viewerOwnerState(
  processes: readonly Pick<DesktopProcess, 'id' | 'type' | 'name' | 'sessionManagerId'>[] | undefined,
  ownerProcessId: string | null | undefined,
  lookup?: ViewerHostLookup,
  host?: Pick<ProcessSource, 'kind' | 'uri'> | null
): ViewerOwnerState {
  const hostKey = lookup?.hostKeyOf(host);
  const owner = ownerProcessId ? processes?.find((p) => p.id === ownerProcessId) : undefined;
  if (owner && !isViewProcess(owner)) {
    const sm = owner.sessionManagerId;
    if (sm && (!lookup || lookup.isLive(sm))) return { kind: 'ready', sessionId: sm };
    return { kind: 'waiting', ownerName: hostKey && lookup ? lookup.hostLabel(hostKey) : owner.name || 'its terminal' };
  }
  // The owner is gone, is a view (an agent chat has no session), or was never named: the host it was on.
  if (hostKey && lookup) {
    const live = lookup.liveOn(hostKey);
    return live ? { kind: 'ready', sessionId: live } : { kind: 'waiting', ownerName: lookup.hostLabel(hostKey) };
  }
  return { kind: 'ready', sessionId: null };
}
