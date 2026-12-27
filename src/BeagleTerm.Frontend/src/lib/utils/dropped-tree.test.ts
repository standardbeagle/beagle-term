import { execFileSync } from 'node:child_process';
import { readFileSync, readdirSync, statSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { droppedItems, tarOf, type DroppedEntry } from './dropped-tree';
import { askForPlace, base64ToBytes, CONNECTION_LOST, placeOnHost, RETRY_WAITS_MS, type PlaceResume, type TryRequest } from './host-file-transfer';
import { useTestTempDir } from '../../test-setup/temp-dir';

const file = (name: string, content: BlobPart, lastModified = Date.UTC(2024, 4, 6, 7, 8, 9)) => new File([content], name, { lastModified });

async function bytesOf(entries: DroppedEntry[], step = Infinity): Promise<Uint8Array> {
  const tar = tarOf(entries);
  const out = new Uint8Array(tar.size);
  for (let at = 0; at < tar.size; at += step) {
    out.set(new Uint8Array(await tar.slice(at, Math.min(tar.size, at + step)).arrayBuffer()), at);
  }
  return out;
}

/** A dropped folder as the browser hands it over: a few children for each call, then none. */
function folder(name: string, children: unknown[], perCall = 2): unknown {
  return {
    isDirectory: true, isFile: false, name,
    createReader: () => {
      let at = 0;
      return { readEntries: (done: (some: unknown[]) => void) => done(children.slice(at, (at += perCall))) };
    },
  };
}
const leaf = (f: File) => ({ isDirectory: false, isFile: true, name: f.name, file: (done: (f: File) => void) => done(f) });
const drop = (tops: { entry: unknown; file: File }[]) => ({
  files: tops.map((t) => t.file),
  // A drag also carries text, which is no file.
  items: [{ kind: 'string' }, ...tops.map((t) => ({ kind: 'file', webkitGetAsEntry: () => t.entry }))],
}) as unknown as DataTransfer;

describe('droppedItems', () => {
  it('lists every file and folder below what was dropped, empty folders too', async () => {
    const lone = file('lone.txt', 'x');
    const tree = folder('proj', [
      leaf(file('a.txt', 'a')), leaf(file('b.txt', 'b')), leaf(file('c.txt', 'c')), folder('empty', []), folder('sub', [leaf(file('d.txt', 'd'))]),
    ]);
    const dropped = droppedItems(drop([{ entry: tree, file: file('proj', '') }, { entry: leaf(lone), file: lone }]));
    expect(dropped.labels).toEqual(['proj/', 'lone.txt']);
    expect((await dropped.read()).map((e) => e.path + (e.file ? '' : '/'))).toEqual(
      ['proj/', 'proj/a.txt', 'proj/b.txt', 'proj/c.txt', 'proj/empty/', 'proj/sub/', 'proj/sub/d.txt', 'lone.txt']);
  });

  it('refuses a name with a line break before anything is sent', async () => {
    const odd = file('a\nb.txt', 'x');
    await expect(droppedItems(drop([{ entry: leaf(odd), file: odd }])).read()).rejects.toThrow('"a b.txt" has a line break');
  });

  it('says which folder it could not read', async () => {
    const bad = { isDirectory: true, name: 'locked', createReader: () => ({ readEntries: (_: unknown, fail: (e: Error) => void) => fail(new Error('no')) }) };
    await expect(droppedItems(drop([{ entry: bad, file: file('locked', '') }])).read()).rejects.toThrow('"locked" can\'t be read');
  });
});

describe('tarOf', () => {
  const temp = useTestTempDir('dropped-tree');

  const long = `${'a-folder-with-a-long-name/'.repeat(9)}deep.txt`;
  const entries: DroppedEntry[] = [
    { path: 'proj', file: null },
    { path: 'proj/empty', file: null },
    { path: 'proj/none.txt', file: file('none.txt', '') },
    { path: "proj/it's größe 図.txt", file: file('x', 'alpha') },
    { path: `proj/${long}`, file: file('deep.txt', 'deep') },
    { path: 'exact.bin', file: file('exact.bin', new Uint8Array(1024).fill(7)) },
    { path: 'big.bin', file: file('big.bin', new Uint8Array(5000).map((_, i) => i % 251)) },
  ];

  it('is a tar that tar itself unpacks', async () => {
    const dir = temp.path;
    writeFileSync(join(dir, 'all.tar'), await bytesOf(entries));
    execFileSync('tar', ['-xf', 'all.tar'], { cwd: dir, stdio: 'pipe' });
    expect(readFileSync(join(dir, 'proj', "it's größe 図.txt"), 'utf8')).toBe('alpha');
    expect(readFileSync(join(dir, 'proj', long), 'utf8')).toBe('deep');
    expect(readFileSync(join(dir, 'proj', 'none.txt'), 'utf8')).toBe('');
    expect(readdirSync(join(dir, 'proj', 'empty'))).toEqual([]);
    expect(new Uint8Array(readFileSync(join(dir, 'big.bin')))).toEqual(new Uint8Array(5000).map((_, i) => i % 251));
    expect(statSync(join(dir, 'big.bin')).mtime.toISOString()).toBe('2024-05-06T07:08:09.000Z');
  });

  it('is the same bytes, however it is cut', async () => {
    const whole = await bytesOf(entries);
    for (const step of [1, 511, 512, 513, 1000, 4096]) expect(Buffer.compare(await bytesOf(entries, step), whole), `cut at ${step}`).toBe(0);
  });

  it('writes the size of a file past 8 GB where a tar has room for it', async () => {
    const size = 9 * 1024 ** 3;
    const huge = { size, lastModified: 0, slice: () => ({ arrayBuffer: async () => new ArrayBuffer(0) }) } as unknown as File;
    const tar = tarOf([{ path: 'huge.bin', file: huge }]);
    expect(tar.size).toBe(3 * 512 + size + 1024);
    const head = new TextDecoder().decode(await tar.slice(0, 1024).arrayBuffer());
    expect(head).toContain('17 path=huge.bin\n');
    expect(head).toContain(`19 size=${size}\n`);
  });
});

describe('placeOnHost', () => {
  afterEach(() => vi.useRealTimers());

  /** A host that takes an upload; `place` answers each request to unpack in turn. */
  function host(place: (() => unknown)[]) {
    const calls: { method: string; payload: Record<string, unknown> }[] = [];
    const taken: number[] = [];
    const tryRequest = (async (method: string, payload: Record<string, unknown> = {}) => {
      calls.push({ method, payload });
      if (method === 'files:uploadBegin') return { ok: true, value: { uploadId: 'u1' } };
      if (method === 'files:uploadChunk') taken.push(...base64ToBytes(payload.data as string));
      if (method === 'files:uploadStatus') return { ok: true, value: { received: taken.length } };
      if (method === 'files:uploadEnd') return { ok: true, value: { path: '/work/x' } };
      if (method === 'files:placeTree') return place.shift()!();
      return { ok: true, value: {} };
    }) as unknown as TryRequest;
    return { calls, tryRequest, methods: () => calls.map((c) => c.method), taken };
  }
  const placed = () => ({ ok: true, value: { path: '/w', files: 1, bytes: 1 } });
  const silent = () => ({ ok: false, error: { message: 'no reply', code: 'timeout' } });
  const refused = (code: string) => () => ({ ok: false, error: { message: `refused: ${code}`, code: 'backend', payload: { code } } });
  const route = () => ({ sessionManagerId: 'sm-1' });
  const tar = tarOf([{ path: 'a', file: file('a', 'a') }]);
  const outcome = (p: Promise<unknown>) => p.then((value) => ({ value }), (error) => ({ error }));

  it('sends the files as a copy on its way, unpacks them, and takes the copy off the host', async () => {
    const h = host([placed]);
    expect(await placeOnHost(tar, '/w', route, h.tryRequest, { resume: { uploadId: null, unpacking: false } })).toEqual({ path: '/w', files: 1, bytes: 1 });
    expect(h.methods()).toEqual(['files:uploadBegin', 'files:uploadChunk', 'files:uploadEnd', 'files:placeTree', 'files:uploadAbort']);
    expect(h.calls[0].payload).toMatchObject({ toPlace: true, size: tar.size, sessionManagerId: 'sm-1' });
    expect(h.calls[3].payload).toEqual({ sessionManagerId: 'sm-1', targetDir: '/w', uploadId: 'u1' });
  });

  it('asks again for an answer that was lost, and sends nothing twice', async () => {
    vi.useFakeTimers();
    const h = host([silent, silent, placed]);
    const done = placeOnHost(tar, '/w', route, h.tryRequest, { resume: { uploadId: null, unpacking: false } });
    await vi.runAllTimersAsync();
    expect((await done).files).toBe(1);
    expect(h.methods().filter((m) => m === 'files:uploadChunk')).toHaveLength(1);
  });

  it('keeps the upload when the host stays away, and Retry goes on with it', async () => {
    vi.useFakeTimers();
    const h = host([...Array.from({ length: RETRY_WAITS_MS.length + 1 }, () => silent), placed]);
    const resume: PlaceResume = { uploadId: null, unpacking: false };
    const lost = outcome(placeOnHost(tar, '/w', route, h.tryRequest, { resume }));
    await vi.runAllTimersAsync();
    expect(await lost).toMatchObject({ error: { code: CONNECTION_LOST } });
    expect(resume.uploadId).toBe('u1');
    expect(h.methods()).not.toContain('files:uploadAbort');

    expect((await placeOnHost(tar, '/w', route, h.tryRequest, { resume })).files).toBe(1);
    expect(h.methods().filter((m) => m === 'files:uploadBegin')).toHaveLength(1);
    expect(h.taken).toHaveLength(tar.size);
  });

  it('does not say nothing was written when the host may have begun', async () => {
    vi.useFakeTimers();
    const h = host([silent, refused('unknown-upload')]);
    const end = outcome(placeOnHost(tar, '/w', route, h.tryRequest, { resume: { uploadId: null, unpacking: false } }));
    await vi.runAllTimersAsync();
    expect(await end).toMatchObject({ error: { code: 'unknown', message: expect.stringContaining('Look there') } });
  });

  it('never sends the files again once the host was asked to unpack them: Retry asks, and says what it does not know', async () => {
    vi.useFakeTimers();
    const h = host([...Array.from({ length: RETRY_WAITS_MS.length + 1 }, () => silent), refused('unknown-upload')]);
    const resume: PlaceResume = { uploadId: null, unpacking: false };
    const lost = outcome(placeOnHost(tar, '/w', route, h.tryRequest, { resume }));
    await vi.runAllTimersAsync();
    await lost;
    await expect(placeOnHost(tar, '/w', route, h.tryRequest, { resume })).rejects.toMatchObject({ code: 'unknown' });
    expect(h.methods().filter((m) => m === 'files:uploadBegin' || m === 'files:uploadChunk')).toHaveLength(2);
  });

  it('keeps the upload when the host stops in the middle, and Retry goes on there', async () => {
    const h = host([refused('disk-full'), placed]);
    const resume: PlaceResume = { uploadId: null, unpacking: false };
    await expect(placeOnHost(tar, '/w', route, h.tryRequest, { resume })).rejects.toMatchObject({ code: 'disk-full' });
    expect(h.methods()).not.toContain('files:uploadAbort');
    expect((await placeOnHost(tar, '/w', route, h.tryRequest, { resume })).files).toBe(1);
    expect(h.methods()).toEqual(['files:uploadBegin', 'files:uploadChunk', 'files:uploadEnd', 'files:placeTree', 'files:placeTree', 'files:uploadAbort']);
  });

  it.each(['same-name', 'bad-name', 'too-many'])('gives up an upload the host can never unpack: %s', async (code) => {
    const h = host([refused(code)]);
    const resume: PlaceResume = { uploadId: null, unpacking: false };
    await expect(placeOnHost(tar, '/w', route, h.tryRequest, { resume })).rejects.toMatchObject({ code });
    expect(h.methods().at(-1)).toBe('files:uploadAbort');
    expect(resume).toEqual({ uploadId: null, unpacking: false });
  });

  it('ends at a cancel during the unpacking, and gives the upload up', async () => {
    const stop = new AbortController();
    const h = host([() => { stop.abort(); return refused('unknown-upload')(); }]);
    await expect(placeOnHost(tar, '/w', route, h.tryRequest, { resume: { uploadId: null, unpacking: false }, signal: stop.signal })).rejects.toMatchObject({ code: 'cancelled' });
    expect(h.methods().at(-1)).toBe('files:uploadAbort');
  });

  it('passes on why a folder can take nothing, before a byte is sent', async () => {
    const h = host([refused('not-a-folder')]);
    await expect(askForPlace('/gone', 10, route(), h.tryRequest)).rejects.toMatchObject({ code: 'not-a-folder' });
    expect(h.methods()).toEqual(['files:placeTree']);
  });
});
