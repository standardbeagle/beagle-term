import { resolve } from 'node:path';
import { describe, expect, it, vi } from 'vitest';
import { createDevTokenReader, devPagePorts, devTokenFile, isDevPageRequest, isForeignPeer, MAX_DEV_TOKEN_BYTES, withDevToken } from './dev-token';

interface FakeFile { text: string; fifo?: boolean; busy?: boolean }

function fakeFs(files: Record<string, FakeFile>) {
  let reads = 0;
  return {
    get reads() { return reads; },
    statSync(path: string) {
      const f = files[path];
      if (!f) throw new Error('ENOENT');
      return { size: Buffer.byteLength(f.text), isFile: () => !f.fifo };
    },
    readFileSync(path: string) {
      reads++;
      if (files[path].busy) throw new Error('EBUSY');
      return files[path].text;
    },
  };
}

describe('dev token', () => {
  it('is the per-port file the start scripts name, unless the variable names one', () => {
    expect(devTokenFile('5281', {}, '/repo')).toBe(resolve('/repo/.beagle-dev/devserver-5281.token'));
    expect(devTokenFile('5280', { BEAGLE_DEV_TOKEN_FILE: '/x/t.token' }, '/repo')).toBe(resolve('/x/t.token'));
  });

  it('is what the file says now: a restarted backend writes another of the same length, perhaps in the same tick', () => {
    const files: Record<string, FakeFile> = { '/t': { text: 'abc\n' } };
    const read = createDevTokenReader('/t', fakeFs(files));
    expect(read()).toBe('abc');
    files['/t'] = { text: 'def\n' };
    expect(read()).toBe('def');
  });

  it('is read again after a read that failed: the backend was writing it', () => {
    const files: Record<string, FakeFile> = { '/t': { text: 'abc', busy: true } };
    const read = createDevTokenReader('/t', fakeFs(files));
    expect(read()).toBeNull();
    files['/t'].busy = false;
    expect(read()).toBe('abc');
  });

  it('refuses a file larger than a token or not a file at all, without reading it, and says so once', () => {
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
    const fs = fakeFs({ '/big': { text: 'x'.repeat(MAX_DEV_TOKEN_BYTES + 1) }, '/fifo': { text: '', fifo: true } });
    const big = createDevTokenReader('/big', fs);
    expect(big()).toBeNull();
    expect(big()).toBeNull();
    expect(warn).toHaveBeenCalledTimes(1);
    expect(warn.mock.calls[0][0]).toContain(String(MAX_DEV_TOKEN_BYTES));
    expect(createDevTokenReader('/fifo', fs)()).toBeNull(); // opening one waits for a writer, and all of Vite with it
    expect(createDevTokenReader('/none', fs)()).toBeNull();
    expect(fs.reads).toBe(0);
    warn.mockRestore();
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

// Any local process can send the page's Host and Origin. On Linux the kernel says whose process it is.
describe('who is at the other end of the connection', () => {
  const row = (local: string, remote: string, state: string, uid: number) =>
    `   1: ${local} ${remote} ${state} 00000000:00000000 00:00000000 00000000  ${uid}        0 12345 1 0000000000000000 20 4 30 10 -1`;
  const head = '  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode';
  // 5273 = 0x1499, 54436 = 0xD4A4
  const table = (...rows: string[]) => ({ '/proc/net/tcp': [head, ...rows].join('\n'), '/proc/net/tcp6': head }) as Record<string, string>;
  const ask = (files: Record<string, string>, uid: number | undefined = 1000) =>
    isForeignPeer({ localPort: 5273, remotePort: 54436 }, uid, (f) => { if (!(f in files)) throw new Error('ENOENT'); return files[f]; });
  const vites = row('0100007F:1499', '0100007F:D4A4', '01', 1000);

  it('is foreign when its socket is another user\'s', () => {
    expect(ask(table(vites, row('0100007F:D4A4', '0100007F:1499', '01', 1001)))).toBe(true);
  });

  it('is not when it is this user\'s, or root\'s (who can read the token file anyway, and relays for WSL)', () => {
    expect(ask(table(vites, row('0100007F:D4A4', '0100007F:1499', '01', 1000)))).toBe(false);
    expect(ask(table(vites, row('0100007F:D4A4', '0100007F:1499', '01', 0)))).toBe(false);
  });

  it('reads the IPv6 table too', () => {
    const v6 = row('00000000000000000000000001000000:D4A4', '00000000000000000000000001000000:1499', '01', 1001);
    expect(ask({ '/proc/net/tcp': head, '/proc/net/tcp6': `${head}\n${v6}` })).toBe(true);
  });

  it('is not decided where the kernel does not say: another system, or a client outside this network namespace', () => {
    expect(ask({})).toBe(false);
    expect(ask(table(vites))).toBe(false);
    expect(ask(table(vites, row('0100007F:D4A4', '0100007F:1499', '01', 1001)), undefined)).toBe(false);
  });

  it('gets no token, whatever headers it sends', () => {
    const page = { headers: { host: '127.0.0.1:5273', origin: 'http://127.0.0.1:5273' } };
    const set: Record<string, string> = {};
    const removed: string[] = [];
    withDevToken(() => 'tok', PORTS, () => true)({ setHeader: (n, v) => { set[n] = v; }, removeHeader: (n) => { removed.push(n); } }, page);
    expect(set).toEqual({});
    expect(removed).toEqual(['x-beagle-dev-token']);
  });
});
