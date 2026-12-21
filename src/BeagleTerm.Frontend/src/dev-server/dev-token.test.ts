import { describe, expect, it } from 'vitest';
import { createDevTokenReader, devPagePorts, devTokenFile, isDevPageRequest, MAX_DEV_TOKEN_BYTES, withDevToken } from './dev-token';

function fakeFs(files: Record<string, { text: string; mtimeMs: number }>) {
  let reads = 0;
  return {
    get reads() { return reads; },
    statSync(path: string) {
      const f = files[path];
      if (!f) throw new Error('ENOENT');
      return { size: Buffer.byteLength(f.text), mtimeMs: f.mtimeMs };
    },
    readFileSync(path: string) {
      reads++;
      return files[path].text;
    },
  };
}

describe('dev token', () => {
  it('is the per-port file the start scripts name, unless the variable names one', () => {
    expect(devTokenFile('5281', {}, '/repo')).toBe('/repo/.beagle-dev/devserver-5281.token');
    expect(devTokenFile('5280', { BEAGLE_DEV_TOKEN_FILE: '/x/t.token' }, '/repo')).toBe('/x/t.token');
  });

  it('is read once per version of the file, and again when a restarted backend rewrites it', () => {
    const files = { '/t': { text: 'abc\n', mtimeMs: 1 } };
    const fs = fakeFs(files);
    const read = createDevTokenReader('/t', fs);
    expect(read()).toBe('abc');
    expect(read()).toBe('abc');
    expect(fs.reads).toBe(1);
    files['/t'] = { text: 'def', mtimeMs: 2 };
    expect(read()).toBe('def');
  });

  it('refuses a file larger than a token, and a missing one, without reading it', () => {
    const fs = fakeFs({ '/big': { text: 'x'.repeat(MAX_DEV_TOKEN_BYTES + 1), mtimeMs: 1 } });
    expect(createDevTokenReader('/big', fs)()).toBeNull();
    expect(createDevTokenReader('/none', fs)()).toBeNull();
    expect(fs.reads).toBe(0);
  });

  it('adds the header only when there is a token', () => {
    const page = { headers: { host: '127.0.0.1:5273', origin: 'http://127.0.0.1:5273' } };
    const set: Record<string, string> = {};
    withDevToken(() => 'tok', PORTS)({ setHeader: (n, v) => { set[n] = v; }, removeHeader: () => {} }, page);
    expect(set['x-beagle-dev-token']).toBe('tok');
    const none: Record<string, string> = {};
    withDevToken(() => null, PORTS)({ setHeader: (n, v) => { none[n] = v; }, removeHeader: () => {} }, page);
    expect(none).toEqual({});
  });

  it('signs nothing for a request that is not the dev page, and strips a header the client brought', () => {
    const set: Record<string, string> = {};
    const removed: string[] = [];
    withDevToken(() => 'tok', PORTS)(
      { setHeader: (n, v) => { set[n] = v; }, removeHeader: (n) => { removed.push(n); } },
      { headers: { host: '127.0.0.1:5273' } }
    );
    expect(set).toEqual({});
    expect(removed).toEqual(['x-beagle-dev-token']);
  });
});

const PORTS = devPagePorts({});

describe('which requests are the dev page', () => {
  const at = (headers: Record<string, string>) => isDevPageRequest({ headers }, PORTS);

  it('is the page when its Origin is the loopback dev origin', () => {
    expect(at({ host: '127.0.0.1:5273', origin: 'http://127.0.0.1:5273' })).toBe(true);
    expect(at({ host: 'localhost:5273', origin: 'http://localhost:5273' })).toBe(true);
    expect(at({ host: '[::1]:5273', origin: 'http://[::1]:5273' })).toBe(true);
  });

  it('is not a client that sends no Origin: any local process, which is what the proxy used to sign', () => {
    expect(at({ host: '127.0.0.1:5273' })).toBe(false);
  });

  it('is not a foreign page, nor a loopback page on another port, nor an opaque origin', () => {
    expect(at({ host: '127.0.0.1:5273', origin: 'https://evil.example' })).toBe(false);
    expect(at({ host: '127.0.0.1:5273', origin: 'http://127.0.0.1:8080' })).toBe(false);
    expect(at({ host: '127.0.0.1:5273', origin: 'null' })).toBe(false);
  });

  it('is not a DNS-rebound page, which names its own host even when it looks same-origin', () => {
    expect(at({ host: 'evil.example:5273', origin: 'http://evil.example:5273' })).toBe(false);
    expect(at({ host: 'evil.example:5273', 'sec-fetch-site': 'same-origin' })).toBe(false);
  });

  it("is the page's own subresource load, which carries no Origin but Sec-Fetch-Site: same-origin", () => {
    expect(at({ host: '127.0.0.1:5273', 'sec-fetch-site': 'same-origin' })).toBe(true);
    expect(at({ host: '127.0.0.1:5273', 'sec-fetch-site': 'cross-site' })).toBe(false);
  });

  it('takes the extra page ports the backend takes (BEAGLE_FRONTEND_PORT)', () => {
    const ports = devPagePorts({ BEAGLE_FRONTEND_PORT: '6000, 6001' });
    expect(isDevPageRequest({ headers: { host: 'localhost:6001', origin: 'http://localhost:6001' } }, ports)).toBe(true);
    expect(isDevPageRequest({ headers: { host: 'localhost:6002', origin: 'http://localhost:6002' } }, ports)).toBe(false);
  });
});
