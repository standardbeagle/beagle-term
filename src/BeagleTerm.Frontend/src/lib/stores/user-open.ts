/**
 * The fact a request carries when it is the user's own act of opening something on a host: `userOpened`, with the
 * disconnects this window had heard of when they pressed it.
 *
 * A host the user disconnected refuses every connect. Opening something new there is the user asking for the host, so
 * the backend connects it, if the request names the disconnect that holds it; a request sent before that disconnect
 * cannot. Whether it is lifted is the backend's decision (`ISessionBridgeManager.OpenedByUser`).
 *
 * Only for what somebody pressed: never a rebind, a restore, a listing the window asks for itself, or a retry after a
 * daemon went away. Those carry nothing and stay refused.
 *
 * It is sent when no host was disconnected too, with an empty list: the backend also lets the web host watch a host the
 * user had removed once they open it again (`RememberedHosts`).
 */

/** Host key → the id of the last disconnect heard of there. Plain: nothing renders it. */
const heard = new Map<string, string>();

/** The backend refuses a longer list whole (`UserOpen.MaxSeen`). */
const MAX_HEARD = 128;

/** A disconnect pressed here, reported by the backend, or found held when the page loaded. */
export function heardDisconnect(connectionKey: string, disconnectId: string): void {
  heard.delete(connectionKey);
  heard.set(connectionKey, disconnectId);
  if (heard.size > MAX_HEARD) heard.delete(heard.keys().next().value!);
}

export interface UserOpened {
  userOpened?: { seenDisconnects: string[] };
}

/** Spread into the payload of a request the user pressed. */
export function userOpened(): UserOpened {
  return { userOpened: { seenDisconnects: [...heard.values()] } };
}

/** The fact as it was when a chat was opened, kept on its `init` until the chat sends its create. */
export function openedWith(init: Record<string, unknown> | null | undefined): UserOpened {
  return init?.userOpened ? { userOpened: init.userOpened as UserOpened['userOpened'] } : {};
}

/** The last argument of `createSessionManager`, present only when there is something to say. */
export function connectOptions(profileId?: string, byUser?: boolean): [{ profileId?: string; byUser?: boolean }?] {
  return profileId || byUser ? [{ ...(profileId ? { profileId } : {}), ...(byUser ? { byUser } : {}) }] : [];
}

/** Test seam. */
export function resetHeardDisconnects(): void {
  heard.clear();
}
