/**
 * A paired device's side of web-host auth (docs/design/web-client/W3-contract.md §2): the device key, pairing,
 * and the silent re-sign that turns the stored key into a session cookie. Used by `/pair` and by the mobile
 * shell (`/m/`, W4). Nothing here runs in the desktop window.
 *
 * The key is a WebCrypto ECDSA P-256 key created NON-extractable and kept in IndexedDB (database `beagle-web`,
 * store `device`, key `current`): script on the page can sign with it but can never read the private half,
 * so a stolen cookie dies in 12 h and a stolen database is useless off this browser. The session token is an
 * HttpOnly cookie the page never sees.
 */

export interface DeviceRecord {
  deviceId: string;
  label: string;
  /** Non-extractable private key; `publicKeyJwk` is the half the host keeps. */
  privateKey: CryptoKey;
  publicKeyJwk: JsonWebKey;
}

export interface SessionInfo {
  deviceId: string;
  label: string;
  scopes: string[];
  expiresAt: string;
  /** Whether the host takes a move of the backlog from this device. Absent on an older host: it does not. */
  mayMovePlan?: boolean;
  /** Whether the host takes an answer to what an agent asks (`project:answerPrompt`) from this device. */
  mayAnswerPrompt?: boolean;
}

export type SessionState = 'ok' | 'unpaired' | 'offline';

const DB_NAME = 'beagle-web';
const STORE = 'device';
const KEY = 'current';
const CROCKFORD = '0123456789ABCDEFGHJKMNPQRSTVWXYZ';

/** The bytes a device signs for a nonce (contract §2.3); must match the host's `DeviceKey.SessionMessage`. */
export function sessionMessage(nonce: string, origin: string): Uint8Array<ArrayBuffer> {
  return new TextEncoder().encode(`beagleterm-session-v1\n${nonce}\n${origin}`);
}

export function base64UrlEncode(bytes: Uint8Array): string {
  let s = '';
  for (const b of bytes) s += String.fromCharCode(b);
  return btoa(s).replace(/=+$/, '').replace(/\+/g, '-').replace(/\//g, '_');
}

function crockford(bytes: Uint8Array): string {
  let out = '';
  let buffer = 0;
  let bits = 0;
  for (const b of bytes) {
    buffer = (buffer << 8) | b;
    bits += 8;
    while (bits >= 5) {
      out += CROCKFORD[(buffer >> (bits - 5)) & 31];
      bits -= 5;
    }
    buffer &= (1 << bits) - 1;
  }
  if (bits > 0) out += CROCKFORD[(buffer << (5 - bits)) & 31];
  return out;
}

/**
 * The short fingerprint both screens show: the RFC 7638 thumbprint of the public key (SHA-256 over
 * `{"crv","kty","x","y"}` in that order), its first 5 bytes in Crockford base32, `XXXX-XXXX`.
 */
export async function fingerprintOf(jwk: JsonWebKey): Promise<string> {
  const canonical = `{"crv":"${jwk.crv}","kty":"${jwk.kty}","x":"${jwk.x}","y":"${jwk.y}"}`;
  const digest = new Uint8Array(await crypto.subtle.digest('SHA-256', new TextEncoder().encode(canonical)));
  const s = crockford(digest.slice(0, 5));
  return `${s.slice(0, 4)}-${s.slice(4)}`;
}

function openDb(): Promise<IDBDatabase> {
  return new Promise((resolve, reject) => {
    const req = indexedDB.open(DB_NAME, 1);
    req.onupgradeneeded = () => req.result.createObjectStore(STORE);
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error);
  });
}

async function withStore<T>(mode: IDBTransactionMode, body: (store: IDBObjectStore) => IDBRequest<T>): Promise<T> {
  const db = await openDb();
  try {
    return await new Promise<T>((resolve, reject) => {
      const tx = db.transaction(STORE, mode);
      const req = body(tx.objectStore(STORE));
      tx.oncomplete = () => resolve(req.result);
      tx.onerror = () => reject(tx.error);
      tx.onabort = () => reject(tx.error);
    });
  } finally {
    db.close();
  }
}

/** The stored device, or null when this browser has not paired (or the record is unusable). */
export async function loadDevice(): Promise<DeviceRecord | null> {
  try {
    const rec = (await withStore('readonly', (s) => s.get(KEY))) as DeviceRecord | undefined;
    return rec && typeof rec.deviceId === 'string' && rec.privateKey ? rec : null;
  } catch {
    return null;
  }
}

export async function saveDevice(rec: DeviceRecord): Promise<void> {
  await withStore('readwrite', (s) => s.put(rec, KEY));
}

export async function forgetDevice(): Promise<void> {
  await withStore('readwrite', (s) => s.delete(KEY));
}

/** A fresh device key pair: the private half non-extractable. */
export async function createDeviceKey(): Promise<{ privateKey: CryptoKey; publicKeyJwk: JsonWebKey }> {
  const pair = await crypto.subtle.generateKey({ name: 'ECDSA', namedCurve: 'P-256' }, false, ['sign', 'verify']);
  const jwk = await crypto.subtle.exportKey('jwk', pair.publicKey);
  return { privateKey: pair.privateKey, publicKeyJwk: { kty: jwk.kty, crv: jwk.crv, x: jwk.x, y: jwk.y } };
}

/** A link that takes the request and never answers is offline: the page waits on these before it can say anything. */
export const ANSWER_MS = 15_000;

async function postJson(path: string, body: unknown): Promise<{ status: number; json: any }> {
  const res = await fetch(path, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
    credentials: 'same-origin',
    cache: 'no-store',
    signal: AbortSignal.timeout(ANSWER_MS),
  });
  let json: any = null;
  try {
    json = await res.json();
  } catch (e) {
    // 204 or not JSON; an answer that stopped half way is no answer.
    if ((e as Error)?.name === 'TimeoutError') throw e;
  }
  return { status: res.status, json };
}

/** Why a pairing step failed, in the host's fixed words (contract §2.1) or `offline` / `denied` / `expired`. */
export class PairError extends Error {
  constructor(readonly code: string) {
    super(code);
  }
}

export interface PairProgress {
  /** The pairing is waiting for the desktop: show this fingerprint so the user can match it. */
  onPending?: (fingerprint: string, expiresAt: string) => void;
  signal?: AbortSignal;
  /** Poll interval (tests shorten it). */
  pollMs?: number;
}

/**
 * Pairs this browser: makes a key, posts the code, waits while the desktop's card is answered, stores the
 * device, then signs in. Resolves with the session; rejects with a {@link PairError}.
 */
export async function pairDevice(code: string, label: string, progress: PairProgress = {}): Promise<SessionInfo> {
  const { privateKey, publicKeyJwk } = await createDeviceKey();
  let start;
  try {
    start = await postJson('/api/pair', { code, publicKeyJwk, label });
  } catch {
    throw new PairError('offline');
  }
  if (start.status !== 201) throw new PairError(start.json?.error ?? 'failed');
  progress.onPending?.(start.json.fingerprint, start.json.expiresAt);

  const pollMs = progress.pollMs ?? 1500;
  for (;;) {
    if (progress.signal?.aborted) throw new PairError('aborted');
    await new Promise((r) => setTimeout(r, pollMs));
    let status;
    try {
      status = await postJson('/api/pair/status', { pairingId: start.json.pairingId });
    } catch {
      continue; // a phone's network blips; the pairing waits on the host
    }
    if (status.status === 404) throw new PairError('expired');
    const state = status.json?.state;
    if (state === 'pending') continue;
    if (state !== 'approved') throw new PairError(state ?? 'failed');
    await saveDevice({ deviceId: status.json.deviceId, label, privateKey, publicKeyJwk });
    const session = await signIn();
    if (session === 'unpaired') throw new PairError('denied');
    if (session === 'offline') throw new PairError('offline');
    return session;
  }
}

/** Challenge + signature → cookie. `unpaired` when the host no longer knows the device. */
export async function signIn(): Promise<SessionInfo | 'unpaired' | 'offline'> {
  const device = await loadDevice();
  if (!device) return 'unpaired';
  try {
    const challenge = await postJson('/api/session/challenge', { deviceId: device.deviceId });
    if (challenge.status === 401) return 'unpaired';
    if (challenge.status !== 200) return 'offline';
    const nonce: string = challenge.json.nonce;
    const sig = new Uint8Array(
      await crypto.subtle.sign({ name: 'ECDSA', hash: 'SHA-256' }, device.privateKey, sessionMessage(nonce, location.origin))
    );
    const session = await postJson('/api/session', { deviceId: device.deviceId, nonce, signature: base64UrlEncode(sig) });
    if (session.status === 200) return session.json as SessionInfo;
    if (session.json?.error === 'unknown-device') return 'unpaired';
    return 'offline';
  } catch {
    return 'offline';
  }
}

/** The current session, or null. */
export async function currentSession(): Promise<SessionInfo | null> {
  try {
    const res = await fetch('/api/session', { credentials: 'same-origin', cache: 'no-store', signal: AbortSignal.timeout(ANSWER_MS) });
    return res.status === 200 ? ((await res.json()) as SessionInfo) : null;
  } catch {
    return null;
  }
}

/**
 * Makes sure a session cookie is in place, re-signing silently with the stored key when it is not. Call it
 * before (re)connecting the socket: `'unpaired'` means pair again; `'offline'` means try later.
 */
export async function ensureDeviceSession(): Promise<SessionState> {
  if (await currentSession()) return 'ok';
  const r = await signIn();
  if (r === 'unpaired') return 'unpaired';
  if (r === 'offline') return 'offline';
  return 'ok';
}

/**
 * Ends the session (the cookie is cleared) and the device's downloads; the device stays paired. A session that ran out is renewed
 * first: downloads outlive it, and only a session can end them.
 */
export async function endSession(): Promise<void> {
  try {
    await ensureDeviceSession();
    await postJson('/api/session/end', {});
  } catch {
    /* offline: the cookie expires on its own */
  }
}
