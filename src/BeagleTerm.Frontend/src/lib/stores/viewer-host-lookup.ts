/**
 * The page's live answers for `viewerOwnerState` (utils/viewer-owner.ts): which session managers are
 * up, and which host a viewer row's recorded source names. Reads the session-manager store, so a
 * `$derived` over it re-resolves a viewer's session when its owner reconnects, its host comes back,
 * or a daemon handover retires the manager it was reading through.
 */
import { sessionManagerStore } from './session-manager.svelte';
import { connectionKeyFromUri, managerConnectionKey } from '$lib/utils/connection';
import { hostLabelOf } from '$lib/utils/host-name';
import type { ViewerHostLookup } from '$lib/utils/viewer-owner';
import type { ProcessSource } from '$lib/types/desktop';

export const liveViewerHosts: ViewerHostLookup = {
  isLive: (id) => sessionManagerStore.getSessionManager(id)?.state === 'connected',
  hostKeyOf: (source) => (!source || source.kind === 'local' || !source.uri ? undefined : connectionKeyFromUri(source.uri)),
  liveOn: (hostKey) => sessionManagerStore.managersOn(hostKey).find((m) => m.state === 'connected')?.id,
  hostLabel: (hostKey) => hostLabelOf(hostKey, sessionManagerStore.managersOn(hostKey)[0]?.hostLabel)
};

/** The host a viewer is opened on: its owner's recorded source, else the host its live session is on. */
export function viewerSourceOf(
  owner: { source?: ProcessSource; sessionManagerId?: string } | undefined
): ProcessSource | undefined {
  if (!owner) return undefined;
  if (owner.source?.kind && owner.source.kind !== 'local' && owner.source.uri) {
    return { kind: owner.source.kind, uri: owner.source.uri };
  }
  const sm = owner.sessionManagerId ? sessionManagerStore.getSessionManager(owner.sessionManagerId) : undefined;
  if (sm && sm.connectionKind !== 'local' && sm.connectionUri && managerConnectionKey(sm)) {
    return { kind: sm.connectionKind, uri: sm.connectionUri };
  }
  return undefined;
}
