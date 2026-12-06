/**
 * The web host (`beagle-web`): a paired device's session, then the socket (W3-contract.md §2.3, §3).
 *
 * The socket's upgrade needs the device's `__Host-bt_session` cookie and the exact Origin; the browser attaches
 * both by itself, so this page never handles a credential. It makes sure the session is live first — silently
 * re-signing with the key stored at pairing when the cookie has lapsed — and only then loads the wire, which
 * opens the socket. When the socket drops (a 12 h cookie ending is close code 4401) the session is ensured again
 * before the bus reconnects: through W3's `messageBridge.setConnectGate` when the bus has it, else as soon as the
 * drop is seen. A device that turns out revoked (`unpaired`) is reported, and the shell shows the pairing screen.
 */
import { ensureDeviceSession, type DeviceSession } from './device-session';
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

/** W3 adds this to the bus (contract §3): run before every connect attempt, skip it while it resolves false. */
interface ConnectGated {
  setConnectGate?: (gate: () => Promise<boolean>) => void;
}

export function pairedTransport(ensure: () => Promise<DeviceSession> = () => ensureDeviceSession()): MobileTransport {
  const lost = new Set<(state: SessionState) => void>();
  const report = (session: DeviceSession) => {
    if (session === 'unpaired') for (const l of lost) l(sessionStateOf(session));
  };

  let gated = false;
  const base = wireTransport('paired', async (load) => {
    const state = sessionStateOf(await ensure());
    if (state.kind !== 'ready' || gated) return state;
    gated = true;
    const wire = await load();
    const bridge = wire.messageBridge as unknown as ConnectGated;
    if (typeof bridge.setConnectGate === 'function') {
      bridge.setConnectGate(async () => {
        const session = await ensure();
        report(session);
        return session === 'ok';
      });
    } else {
      // An older bus reconnects every 2 s on its own; re-sign when it drops, so the next attempt has a cookie.
      wire.onConnectionChange((c) => {
        if (c.status === 'disconnected') void ensure().then(report);
      });
    }
    return state;
  });

  return {
    ...base,
    onSessionLost(handler) {
      lost.add(handler);
      return () => lost.delete(handler);
    }
  };
}
