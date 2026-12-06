/**
 * The dev server's `/ws` (`--dev-server`, and the Vite proxy in front of it): no pairing, any loopback page.
 * This is the backend E2E already drives the desktop frontend against, so the mobile shell is tested against
 * the same daemon state the window sees. Never used by a built bundle (`chooseTransport`).
 */
import { wireTransport, type MobileTransport } from './transport';

export function devTransport(): MobileTransport {
  return {
    ...wireTransport('dev', async (load) => {
      await load();
      return { kind: 'ready' };
    }),
    // The dev server is the desktop's own backend: what a newly paired device gets (no Full terminal).
    scopes: async () => [...DEV_SCOPES]
  };
}

/** A paired device's default scopes (W3: observe and respond; Full terminal is off until the user turns it on). */
export const DEV_SCOPES = ['observe', 'respond'] as const;
