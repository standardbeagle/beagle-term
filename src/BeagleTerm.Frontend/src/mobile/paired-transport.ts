/**
 * The web host (`beagle-web`): a paired device's session, then the socket (W3-contract.md §2.3, §3).
 *
 * The socket's upgrade needs the device's `__Host-bt_session` cookie and the exact Origin; the browser attaches
 * both by itself, so this page never handles a credential. It makes sure the session is live first — silently
 * re-signing with the key stored at pairing when the cookie has lapsed (`ensureDeviceSession`, W3's
 * `$lib/web/device-auth`) — and only then loads the wire, which opens the socket. Every later connect runs the
 * bus's connect gate (`messageBridge.setConnectGate`): a live session connects, an unreachable host waits and
 * retries, and a device that turns out revoked (`unpaired`) stops the bus and is reported, so the shell shows the
 * pairing screen.
 */
import { currentSession, ensureDeviceSession, type SessionState as DeviceSession } from '$lib/web/device-auth';
import { planAccess } from '$lib/stores/plan-access.svelte';
import { downloadToDevice } from './device-download';
import { showOnDevice } from './file-show';
import { wireTransport, type MobileTransport, type SessionState } from './transport';

export const UNPAIRED_MESSAGE =
  'This phone is not paired. On your computer, open BeagleTerm › Settings › Remote access and scan the code.';
export const OFFLINE_MESSAGE = 'Could not reach your computer. Is Tailscale connected?';

/** What a device session means for the page. Pure, for tests. */
export function sessionStateOf(session: DeviceSession): SessionState {
  if (session === 'ok') return { kind: 'ready' };
  if (session === 'unpaired') return { kind: 'unpaired', message: UNPAIRED_MESSAGE };
  return { kind: 'error', message: OFFLINE_MESSAGE };
}

/** The bus's connect gate for a device session (W3-contract.md §3): ok connects, offline waits, unpaired stops. */
export function gateOf(session: DeviceSession): 'connect' | 'wait' | 'stop' {
  if (session === 'ok') return 'connect';
  return session === 'unpaired' ? 'stop' : 'wait';
}

export function pairedTransport(ensure: () => Promise<DeviceSession> = () => ensureDeviceSession()): MobileTransport {
  planAccess.unasked();
  const lost = new Set<(state: SessionState) => void>();
  const report = (session: DeviceSession) => {
    if (session === 'unpaired') for (const l of lost) l(sessionStateOf(session));
  };

  let gated = false;
  const base = wireTransport('paired', async (load) => {
    const state = sessionStateOf(await ensure());
    if (state.kind !== 'ready' || gated) return state;
    const wire = await load();
    wire.messageBridge.setConnectGate(async () => {
      const session = await ensure();
      report(session);
      return gateOf(session);
    });
    // Only now: a wire that did not load is loaded by the next start, not taken for one that is there.
    gated = true;
    return state;
  });

  return {
    ...base,
    async scopes() {
      const session = await currentSession();
      if (session) planAccess.ofDevice(session.mayMovePlan === true, session.mayAnswerPrompt ?? null, session.scopes?.includes('files') ?? false);
      return session?.scopes ?? ['observe'];
    },
    saveFile: downloadToDevice,
    showFile: showOnDevice,
    onSessionLost(handler) {
      lost.add(handler);
      return () => lost.delete(handler);
    }
  };
}
