/**
 * The dev server's `/ws` (`--dev-server`, and the Vite proxy in front of it): no pairing, any loopback page.
 * This is the backend E2E already drives the desktop frontend against, so the mobile shell is tested against
 * the same daemon state the window sees. Never used by a built bundle (`chooseTransport`).
 */
import { planAccess } from '$lib/stores/plan-access.svelte';
import { downloadFromHost } from '$lib/utils/host-file-transfer';
import type { SaveFile } from './device-download';
import { wireTransport, type MobileTransport } from './transport';

export function devTransport(): MobileTransport {
  planAccess.unasked();
  return {
    ...wireTransport('dev', async (load) => {
      await load();
      return { kind: 'ready' };
    }),
    // The dev server is the desktop's own backend: what a newly paired device gets (no Full terminal), plus what the
    // page's `?scopes=` names, so a test can show the controls a granted scope offers (there is no gate here to ask).
    scopes: async () => {
      const scopes = [...DEV_SCOPES, ...devGrantedScopes(typeof location === 'undefined' ? '' : location.search)];
      planAccess.ofDevice(scopes.includes('agents'), scopes.includes('respond'), scopes.includes('files'));
      return scopes;
    },
    saveFile: devSaveFile
  };
}

/**
 * There is no web host behind the dev page to stream from, so a test's small file goes through the socket and memory.
 * `web-pairing.spec.ts` drives the real way, from the web host.
 */
const devSaveFile: SaveFile = async ({ path, processId, sessionManagerId }) => {
  const { tryRequest } = await import('$lib/stores/rpc');
  const file = await downloadFromHost(path, sessionManagerId ? { sessionManagerId } : {}, tryRequest, { processId, maxBytes: 10 * 1024 * 1024 });
  const url = URL.createObjectURL(file.blob);
  const a = Object.assign(document.createElement('a'), { href: url, download: file.name });
  a.click();
  setTimeout(() => URL.revokeObjectURL(url), 60_000);
  return { name: file.name, size: file.blob.size };
};

/** A paired device's default scopes (W3: observe and respond; Full terminal is off until the user turns it on). */
export const DEV_SCOPES = ['observe', 'respond'] as const;

/** The scopes a dev page's `?scopes=terminal,agents` grants on top of {@link DEV_SCOPES}: only ones a user can grant. */
export function devGrantedScopes(search: string): string[] {
  const named = new URLSearchParams(search).get('scopes')?.split(',') ?? [];
  return [...new Set(named.map((s) => s.trim()).filter((s) => GRANTABLE.includes(s)))];
}

const GRANTABLE = ['terminal', 'agents', 'files', 'chats', 'approve'];
