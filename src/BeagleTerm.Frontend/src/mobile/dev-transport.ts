/**
 * The dev server's `/ws` (`--dev-server`, and the Vite proxy in front of it): no pairing, any loopback page.
 * This is the backend E2E already drives the desktop frontend against, so the mobile shell is tested against
 * the same daemon state the window sees. Never used by a built bundle (`chooseTransport`).
 */
import { wireTransport, type MobileTransport } from './transport';

export function devTransport(): MobileTransport {
  return wireTransport('dev', async (load) => {
    await load();
    return { kind: 'ready' };
  });
}
