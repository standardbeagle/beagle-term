import { afterEach, describe, expect, it, vi } from 'vitest';
import { ANSWER_MS, base64UrlEncode, createDeviceKey, currentSession, pairDevice, fingerprintOf, sessionMessage } from './device-auth';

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

  describe('the fingerprint a pairing shows', () => {
    afterEach(() => vi.unstubAllGlobals());

    /** A host that takes the pairing and answers with what `answer` makes of the key it was sent. */
    function stubHost(answer: (key: JsonWebKey) => Promise<string | undefined>) {
      const host = { paths: [] as string[], key: undefined as JsonWebKey | undefined };
      vi.stubGlobal('fetch', async (path: string, init: RequestInit) => {
        host.paths.push(path);
        host.key = JSON.parse(init.body as string).publicKeyJwk as JsonWebKey;
        const body = { pairingId: 'p1', fingerprint: await answer(host.key), expiresAt: '2026-01-01T00:00:00Z' };
        return new Response(JSON.stringify(body), { status: 201 });
      });
      return host;
    }

    it('is the one of the key this page sent', async () => {
      const host = stubHost(fingerprintOf);
      const stop = new AbortController();
      const onPending = vi.fn(() => stop.abort());
      await expect(pairDevice('c', 'phone', { onPending, signal: stop.signal })).rejects.toMatchObject({ code: 'aborted' });
      expect(onPending).toHaveBeenCalledExactlyOnceWith(await fingerprintOf(host.key!), '2026-01-01T00:00:00Z');
    });

    it.each([
      ['names another', 'RWEG-2W0F'],
      ['names none', undefined],
    ])('is not shown, and the pairing stops, when the host %s', async (_, answer) => {
      const host = stubHost(async () => answer);
      const onPending = vi.fn();
      await expect(pairDevice('c', 'phone', { onPending })).rejects.toMatchObject({ code: 'fingerprint-mismatch' });
      expect(onPending).not.toHaveBeenCalled();
      expect(host.paths).toEqual(['/api/pair']);
    });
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
