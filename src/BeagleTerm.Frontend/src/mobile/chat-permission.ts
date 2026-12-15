/**
 * One `/acp` chat's permission level on the phone: which levels this device may choose, the one act that changes it, and
 * a refusal in words. The chat view shows the level its watch reports (`chat-model.ts`).
 *
 * Nothing is decided here: the chat's session server decides who may set what (`AcpPermissionAuthority` — a paired phone
 * counts as the user, a remote window), and the web host's device gate lets a phone choose Allow all only with Full
 * terminal (`terminal`). The phone shows the level the host answered with, never the one it asked for.
 *
 * The vocabulary is `$lib/stores/acp-permission.svelte` — a leaf with no imports, which the phone may load.
 */
import { ACP_PERMISSION_LEVELS, confirmsLevel, parseAcpPermission, type AcpPermissionLevel } from '$lib/stores/acp-permission.svelte';
import type { RpcError } from '$lib/stores/rpc';
import type { MobileTransport } from './transport';

/** The device scope Allow all needs (the web host's `DeviceGate` refuses it without Full terminal). */
export const ALLOW_ALL_SCOPE = 'terminal';

/** What the phone says about Allow all when the device does not have the scope, or the host refused it for that. */
export const ALLOW_ALL_NEEDS_TERMINAL =
  'Allow all and BeagleTerm reviews need Full terminal on this phone. Turn it on in Settings › Remote access on your computer.';

/** Whether a device with these scopes may choose Allow all (the host's device gate decides; this only says so first). */
export function canAllowAll(scopes: readonly string[]): boolean {
  return scopes.includes(ALLOW_ALL_SCOPE);
}

/** One choice of the level control: whether this device may make it, and why not when it may not. */
export interface LevelChoice {
  level: AcpPermissionLevel;
  allowed: boolean;
  reason: string | null;
}

/** The choices, in order, for a device that does or does not have Full terminal. */
export function levelChoices(allowAll: boolean): LevelChoice[] {
  return ACP_PERMISSION_LEVELS.map((level) =>
    confirmsLevel(level) && !allowAll
      ? { level, allowed: false, reason: ALLOW_ALL_NEEDS_TERMINAL }
      : { level, allowed: true, reason: null });
}

/** One chat, as a request names it: its session id, and its host's route id (null or absent: this computer). */
export interface ChatTarget {
  sessionId: string;
  sessionManagerId?: string | null;
}

/**
 * Asks the chat's host to change one chat's level: `{ ok: true, level }` with the level the host answered with, or
 * `{ ok: false, text }` with the refusal in words. For a chat view that holds one chat; the list uses it too.
 */
export async function setChatLevel(
  transport: Pick<MobileTransport, 'request'>,
  target: ChatTarget,
  level: AcpPermissionLevel
): Promise<{ ok: true; level: AcpPermissionLevel } | { ok: false; text: string }> {
  const outcome = await transport.request<{ level?: unknown }>('acp:setPermission', {
    sessionId: target.sessionId,
    level,
    ...(target.sessionManagerId ? { sessionManagerId: target.sessionManagerId } : {})
  });
  if (!outcome.ok) return { ok: false, text: setRefusalText(outcome.error, level) };
  return { ok: true, level: parseAcpPermission(outcome.value?.level) ?? level };
}

/** A refusal of `acp:setPermission` in the words the phone shows. */
export function setRefusalText(error: Pick<RpcError, 'message'> & { payload?: unknown }, level: AcpPermissionLevel): string {
  const p = error.payload && typeof error.payload === 'object' ? (error.payload as Record<string, unknown>) : null;
  const code = typeof p?.code === 'string' ? p.code : null;
  switch (code) {
    case 'forbidden':
    case 'scope':
      return confirmsLevel(level) ? ALLOW_ALL_NEEDS_TERMINAL : 'This phone may not change that. Turn it on in Settings › Remote access on your computer.';
    case 'unsupported':
      return 'BeagleTerm on that host is older than permission levels. Update it to change them from here.';
    case 'not-found':
      return 'That chat has ended.';
    default:
      return error.message || 'The level was not changed.';
  }
}
