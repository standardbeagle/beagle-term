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
  // A remote host whose key is not known yet (psremote:// before its first connect) is keyed by its URI, which no
  // session matches, so the viewer waits. "No key" would mean this machine, where the same path is another file.
  hostKeyOf: (source) => (!source || source.kind === 'local' || !source.uri
    ? undefined : connectionKeyFromUri(source.uri) ?? source.uri),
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

/**
 * The host a `window.call` came from (its connection key) as a source a viewer row records: a live or
 * known session manager on that host says its URI. Undefined for this machine, or a host this page
 * holds no manager for. A retired manager still says it: "undefined" would open this machine's file.
 */
export function viewerSourceForHostKey(hostKey: string | null | undefined): (ProcessSource & { uri: string }) | undefined {
  if (!hostKey || hostKey === 'local') return undefined;
  const sm = [...sessionManagerStore.sessionManagers.values()]
    .find((m) => m.connectionKind !== 'local' && m.connectionUri && managerConnectionKey(m) === hostKey);
  return sm?.connectionUri ? { kind: sm.connectionKind, uri: sm.connectionUri } : undefined;
}

/**
 * The host a viewer looked on, as a person names it, for "Not found on <host>": the host of the
 * session it read through, else the host it is bound to, else this machine.
 */
export function viewerHostLabel(
  sessionId: string | null | undefined,
  host?: Pick<ProcessSource, 'kind' | 'uri'> | null
): string {
  const sm = sessionId ? sessionManagerStore.getSessionManager(sessionId) : undefined;
  if (sm) return hostLabelOf(managerConnectionKey(sm) ?? 'local', sm.hostLabel);
  const key = liveViewerHosts.hostKeyOf(host);
  if (key) return liveViewerHosts.hostLabel(key);
  return hostLabelOf('local');
}
