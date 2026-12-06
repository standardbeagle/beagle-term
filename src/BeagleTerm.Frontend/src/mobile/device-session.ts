/**
 * A paired device's session on the web host, as W3-contract.md §2.3 specifies it: `GET /api/session` says
 * whether the cookie is live; when it is not, the device re-signs silently with the key it stored at pairing
 * (challenge, then a signature over `beagleterm-session-v1\n<nonce>\n<origin>`). Only `unknown-device` means
 * the phone must pair again. No credential is ever handled here: the key is a non-extractable `CryptoKey`
 * and the cookie is `HttpOnly`.
 *
 * W3 ships the same function as `ensureDeviceSession()` in `$lib/web/device-auth.ts` (contract §2.3). Until it
 * is merged this is the mobile shell's copy, written to the contract; once it is, `paired-transport.ts` takes
 * W3's and this file goes.
 */

export type DeviceSession = 'ok' | 'unpaired' | 'offline';

export interface StoredDevice {
  deviceId: string;
  key: CryptoKey;
}

export interface DeviceSessionDeps {
  fetch: typeof fetch;
  /** The device stored at pairing (IndexedDB `beagle-web` / `device` / `current`), or null. */
  loadDevice: () => Promise<StoredDevice | null>;
  sign: (key: CryptoKey, data: Uint8Array) => Promise<ArrayBuffer>;
  origin: () => string;
}

export const SESSION_CONTEXT = 'beagleterm-session-v1';

const json = (body: unknown): RequestInit => ({
  method: 'POST',
  credentials: 'same-origin',
  cache: 'no-store',
  headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify(body)
});

async function errorCode(res: Response): Promise<string | null> {
  try {
    const body = (await res.json()) as { error?: unknown };
    return typeof body.error === 'string' ? body.error : null;
  } catch {
    return null;
  }
}

export function base64Url(bytes: ArrayBuffer): string {
  let s = '';
  for (const b of new Uint8Array(bytes)) s += String.fromCharCode(b);
  return btoa(s).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

/** The bytes a session signature covers (contract §2.3). */
export function sessionMessage(nonce: string, origin: string): Uint8Array {
  return new TextEncoder().encode(`${SESSION_CONTEXT}\n${nonce}\n${origin}`);
}

/** Re-signs once: a fresh challenge, a signature, the cookie. */
async function signIn(d: DeviceSessionDeps, device: StoredDevice): Promise<DeviceSession | 'retry'> {
  const challenge = await d.fetch('/api/session/challenge', json({ deviceId: device.deviceId }));
  if (challenge.status === 401) return 'unpaired';
  if (!challenge.ok) return 'offline';
  const { nonce } = (await challenge.json()) as { nonce?: unknown };
  if (typeof nonce !== 'string') return 'offline';
  const signature = await d.sign(device.key, sessionMessage(nonce, d.origin()));
  const session = await d.fetch('/api/session', json({ deviceId: device.deviceId, nonce, signature: base64Url(signature) }));
  if (session.ok) return 'ok';
  if (session.status === 401) {
    const code = await errorCode(session);
    // A nonce that lapsed between the two requests is worth one more try; anything else is the device.
    return code === 'bad-nonce' ? 'retry' : code === 'unknown-device' ? 'unpaired' : 'offline';
  }
  return 'offline';
}

export async function ensureDeviceSession(deps: Partial<DeviceSessionDeps> = {}): Promise<DeviceSession> {
  const d: DeviceSessionDeps = { ...defaultDeps(), ...deps };
  try {
    const probe = await d.fetch('/api/session', { method: 'GET', credentials: 'same-origin', cache: 'no-store' });
    if (probe.ok) return 'ok';
    if (probe.status !== 401) return 'offline';
    const device = await d.loadDevice();
    if (!device) return 'unpaired';
    const first = await signIn(d, device);
    if (first !== 'retry') return first;
    const second = await signIn(d, device);
    return second === 'retry' ? 'offline' : second;
  } catch {
    return 'offline';
  }
}

function defaultDeps(): DeviceSessionDeps {
  return {
    fetch: (...a) => fetch(...a),
    loadDevice: loadStoredDevice,
    sign: (key, data) => crypto.subtle.sign({ name: 'ECDSA', hash: 'SHA-256' }, key, data as BufferSource),
    origin: () => location.origin
  };
}

/** The device W3's pairing page stored: IndexedDB `beagle-web`, store `device`, key `current`. */
function loadStoredDevice(): Promise<StoredDevice | null> {
  return new Promise((resolve) => {
    if (typeof indexedDB === 'undefined') return resolve(null);
    const open = indexedDB.open('beagle-web');
    open.onerror = () => resolve(null);
    // Never create the database here: a phone that has not paired has none, and that is the answer.
    open.onupgradeneeded = () => {
      open.transaction?.abort();
      resolve(null);
    };
    open.onsuccess = () => {
      const db = open.result;
      if (!db.objectStoreNames.contains('device')) {
        db.close();
        return resolve(null);
      }
      const get = db.transaction('device', 'readonly').objectStore('device').get('current');
      get.onerror = () => {
        db.close();
        resolve(null);
      };
      get.onsuccess = () => {
        db.close();
        const v = get.result as Partial<StoredDevice> | undefined;
        resolve(v && typeof v.deviceId === 'string' && v.key ? { deviceId: v.deviceId, key: v.key } : null);
      };
    };
  });
}
