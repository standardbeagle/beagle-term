import { describe, expect, it } from 'vitest';
import { createDevTokenReader, devTokenFile, MAX_DEV_TOKEN_BYTES, withDevToken } from './dev-token';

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
    const set: Record<string, string> = {};
    withDevToken(() => 'tok')({ setHeader: (n, v) => { set[n] = v; } });
    expect(set['x-beagle-dev-token']).toBe('tok');
    const none: Record<string, string> = {};
    withDevToken(() => null)({ setHeader: (n, v) => { none[n] = v; } });
    expect(none).toEqual({});
  });
});
