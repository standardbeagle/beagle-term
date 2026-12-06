/**
 * The wire the mobile transports share, behind one lazily imported module (see `transport.ts`): importing
 * `messages.ts` opens its socket, so nothing may import this before the transport has earned the socket.
 */
export { tryRequest } from '$lib/stores/rpc';
export { on, onConnectionChange, getConnectionStatus, messageBridge } from '$lib/stores/messages';
