import { describe, it, expect, vi } from 'vitest';
import { mobileRoute } from '../../vite.config';
import { pairedTransport, sessionStateOf } from './paired-transport';
import { ensureDeviceSession, sessionMessage, base64Url, type DeviceSessionDeps } from './device-session';

describe('paired transport', () => {
  it('reads a device session: ok is ready, unpaired asks to pair, offline is a retry', () => {
    expect(sessionStateOf('ok')).toEqual({ kind: 'ready' });
    expect(sessionStateOf('unpaired').kind).toBe('unpaired');
    expect(sessionStateOf('offline').kind).toBe('error');
  });

  it('never opens the wire for a phone that is not paired', async () => {
    const t = pairedTransport(async () => 'unpaired');
    expect((await t.start()).kind).toBe('unpaired');
    // The wire was never loaded, so nothing can be asked over it.
    expect(() => t.on('post:changed', () => {})).toThrow(/before start/);
    expect(t.linkStatus()).toBe('connecting');
  });
});

/** A fake web host answering W3-contract.md §2.3, recording what it was sent. */
function host(answers: Record<string, Array<{ status: number; body?: unknown }>>) {
  const calls: Array<{ path: string; method: string; body: unknown }> = [];
  const fetchImpl = vi.fn(async (path: string, init?: RequestInit) => {
    calls.push({ path, method: init?.method ?? 'GET', body: init?.body ? JSON.parse(String(init.body)) : null });
    const queue = answers[`${init?.method ?? 'GET'} ${path}`] ?? [];
    const next = queue.shift() ?? { status: 500 };
    return new Response(next.body === undefined ? null : JSON.stringify(next.body), { status: next.status });
  });
  return { calls, fetch: fetchImpl as unknown as typeof fetch };
}

const key = {} as CryptoKey;
const deps = (h: ReturnType<typeof host>, device: { deviceId: string; key: CryptoKey } | null = { deviceId: 'd_1', key }): Partial<DeviceSessionDeps> => ({
  fetch: h.fetch,
  loadDevice: async () => device,
  sign: async () => new Uint8Array([1, 2, 3]).buffer,
  origin: () => 'https://box.tail.ts.net:8443'
});

describe('ensureDeviceSession (W3-contract.md §2.3)', () => {
  it('is ok when the cookie is live, and signs nothing', async () => {
    const h = host({ 'GET /api/session': [{ status: 200, body: { deviceId: 'd_1' } }] });
    expect(await ensureDeviceSession(deps(h))).toBe('ok');
    expect(h.calls.map((c) => c.path)).toEqual(['/api/session']);
  });

  it('re-signs silently with the stored key when the session lapsed', async () => {
    const h = host({
      'GET /api/session': [{ status: 401, body: { error: 'no-session' } }],
      'POST /api/session/challenge': [{ status: 200, body: { nonce: 'NONCE' } }],
      'POST /api/session': [{ status: 200, body: { deviceId: 'd_1' } }]
    });
    const sign = vi.fn(async () => new Uint8Array([1, 2, 3]).buffer);
    expect(await ensureDeviceSession({ ...deps(h), sign })).toBe('ok');
    expect(h.calls[1]).toMatchObject({ path: '/api/session/challenge', body: { deviceId: 'd_1' } });
    expect(h.calls[2]).toMatchObject({ path: '/api/session', body: { deviceId: 'd_1', nonce: 'NONCE', signature: 'AQID' } });
    // The signature covers the context, the nonce and this page's origin.
    expect(new TextDecoder().decode((sign.mock.calls[0] as unknown as [CryptoKey, Uint8Array])[1]))
      .toBe('beagleterm-session-v1\nNONCE\nhttps://box.tail.ts.net:8443');
  });

  it('asks for a fresh nonce once when the first lapsed', async () => {
    const h = host({
      'GET /api/session': [{ status: 401 }],
      'POST /api/session/challenge': [{ status: 200, body: { nonce: 'A' } }, { status: 200, body: { nonce: 'B' } }],
      'POST /api/session': [{ status: 401, body: { error: 'bad-nonce' } }, { status: 200, body: {} }]
    });
    expect(await ensureDeviceSession(deps(h))).toBe('ok');
  });

  it('is unpaired with no stored device, or when the host no longer knows it; offline when it cannot be asked', async () => {
    expect(await ensureDeviceSession(deps(host({ 'GET /api/session': [{ status: 401 }] }), null))).toBe('unpaired');
    expect(await ensureDeviceSession(deps(host({
      'GET /api/session': [{ status: 401 }],
      'POST /api/session/challenge': [{ status: 401, body: { error: 'unknown-device' } }]
    })))).toBe('unpaired');
    expect(await ensureDeviceSession(deps(host({ 'GET /api/session': [{ status: 502 }] })))).toBe('offline');
    expect(await ensureDeviceSession({ ...deps(host({})), fetch: (async () => { throw new TypeError('network'); }) as unknown as typeof fetch }))
      .toBe('offline');
  });

  it('encodes as the contract says: base64url without padding, UTF-8 message', () => {
    expect(base64Url(new Uint8Array([0xfb, 0xff]).buffer)).toBe('-_8');
    expect(new TextDecoder().decode(sessionMessage('n', 'o'))).toBe('beagleterm-session-v1\nn\no');
  });
});

describe('the /m/ route on the dev server', () => {
  it('serves mobile.html at /m and /m/, keeping the query, and nothing else under /m', () => {
    expect(mobileRoute('/m')).toBe('/mobile.html');
    expect(mobileRoute('/m/')).toBe('/mobile.html');
    expect(mobileRoute('/m/?debug=1')).toBe('/mobile.html?debug=1');
    expect(mobileRoute('/m/assets/x.js')).toBe('/m/assets/x.js');
    expect(mobileRoute('/mx')).toBe('/mx');
    expect(mobileRoute('/')).toBe('/');
  });
});
