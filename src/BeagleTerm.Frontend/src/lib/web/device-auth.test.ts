import { describe, expect, it, vi } from 'vitest';
import { ANSWER_MS, base64UrlEncode, createDeviceKey, currentSession, endSession, pairDevice, fingerprintOf, sessionMessage } from './device-auth';

// The P-256 base point: the same vector `DeviceKeyTests` holds the host to, so phone and desktop show one code.
const G = { kty: 'EC', crv: 'P-256', x: 'axfR8uEsQkf4vOblY6RA8ncDfYEt6zOg9KE5RdiYwpY', y: 'T-NC4v4af5uO5-tKfA-eFivOM1drMV7Oy7ZAaDe_UfU' };

describe('device-auth', () => {
  it('computes the fingerprint the host computes', async () => {
    expect(await fingerprintOf(G)).toBe('RWEG-2W0F');
  });

  it('ignores JWK members outside the thumbprint', async () => {
    expect(await fingerprintOf({ ...G, ext: true, key_ops: ['verify'] } as JsonWebKey)).toBe('RWEG-2W0F');
  });

  it('signs exactly the domain, the nonce and the origin', () => {
    expect(new TextDecoder().decode(sessionMessage('n0nce', 'https://box.ts.net:8443'))).toBe(
      'beagleterm-session-v1\nn0nce\nhttps://box.ts.net:8443'
    );
  });

  it('makes sure there is a session to end before it signs out', async () => {
    const asked: string[] = [];
    vi.stubGlobal('fetch', async (path: string, init?: RequestInit) => {
      asked.push(`${init?.method ?? 'GET'} ${path}`);
      return new Response('{}', { status: 200 });
    });
    try {
      await endSession();
    } finally {
      vi.unstubAllGlobals();
    }
    expect(asked).toEqual(['GET /api/session', 'POST /api/session/end']);
  });

  it('gives up on a host that takes the request and never answers', async () => {
    const limits: AbortController[] = [];
    const timeout = vi.spyOn(AbortSignal, 'timeout').mockImplementation(() => {
      const c = new AbortController();
      limits.push(c);
      return c.signal;
    });
    vi.stubGlobal('fetch', (_: string, init?: RequestInit) => new Promise((_ok, fail) => {
      init?.signal?.addEventListener('abort', () => fail(init.signal!.reason));
    }));
    const runOut = async () => {
      await vi.waitFor(() => expect(limits).toHaveLength(1));
      limits.pop()!.abort(new DOMException('timed out', 'TimeoutError'));
    };
    try {
      const session = currentSession();
      await runOut();
      expect(await session).toBeNull();
      const paired = pairDevice('123456', 'phone').then(() => 'paired', (e) => e.code);
      await runOut();
      expect(await paired).toBe('offline');
      expect(timeout).toHaveBeenCalledWith(ANSWER_MS);
    } finally {
      timeout.mockRestore();
      vi.unstubAllGlobals();
    }
  });

  it('encodes base64url without padding', () => {
    expect(base64UrlEncode(new Uint8Array([0xfb, 0xff, 0xfe]))).toBe('-__-');
    expect(base64UrlEncode(new Uint8Array([1]))).toBe('AQ');
  });

  it('makes a non-extractable private key and a public JWK with only the thumbprint members', async () => {
    const { privateKey, publicKeyJwk } = await createDeviceKey();
    expect(privateKey.extractable).toBe(false);
    expect(Object.keys(publicKeyJwk).sort()).toEqual(['crv', 'kty', 'x', 'y']);
    await expect(crypto.subtle.exportKey('jwk', privateKey)).rejects.toBeDefined();
    expect(await fingerprintOf(publicKeyJwk)).toMatch(/^[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}$/);
  });
});
