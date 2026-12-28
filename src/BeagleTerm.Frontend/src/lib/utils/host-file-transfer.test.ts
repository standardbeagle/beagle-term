import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  attachToHost,
  base64ToBytes,
  claimDrop,
  downloadFromHost,
  droppedFiles,
  insertTextFor,
  isClaimedDrop,
  TransferError,
  UPLOAD_CHUNK_BYTES,
  type TryRequest
} from './host-file-transfer';

type Call = { method: string; payload: Record<string, unknown> };

/** A host that keeps what it is sent, like `paste.file*` behind `files:*`. */
function host(options: { refuse?: Record<string, { message: string; code: string }> } = {}) {
  const calls: Call[] = [];
  const received: Uint8Array[] = [];
  const tryRequest = vi.fn(async (method: string, payload: Record<string, unknown> = {}) => {
    calls.push({ method, payload });
    const refusal = options.refuse?.[method];
    if (refusal) {
      return { ok: false, error: { message: refusal.message, code: 'backend', payload: { code: refusal.code } } };
    }
    switch (method) {
      case 'files:uploadBegin':
        return { ok: true, value: { uploadId: 'u1', chunkBytes: 196608 } };
      case 'files:uploadChunk':
        received.push(base64ToBytes(payload.data as string));
        return { ok: true, value: { received: 0 } };
      case 'files:uploadEnd':
        return { ok: true, value: { path: '/home/me/.config/beagleterm/pasted-files/x/a b.txt', insert: "'/home/me/a b.txt'", name: 'a_b.txt', bytes: 3 } };
      default:
        return { ok: true, value: {} };
    }
  }) as unknown as TryRequest;
  return { calls, received, tryRequest };
}

describe('attachToHost', () => {
  it('sends the file in chunks no bigger than a phone frame allows, and returns what the host says to type', async () => {
    const h = host();
    const bytes = new Uint8Array(UPLOAD_CHUNK_BYTES * 2 + 10).map((_, i) => i % 251);
    const done = await attachToHost(new Blob([bytes]), 'a b.txt', { sessionManagerId: 'sm-1' }, h.tryRequest);

    expect(done.insert).toBe("'/home/me/a b.txt'");
    expect(h.calls.map((c) => c.method)).toEqual(['files:uploadBegin', 'files:uploadChunk', 'files:uploadChunk', 'files:uploadChunk', 'files:uploadEnd']);
    expect(h.calls[0].payload).toMatchObject({ sessionManagerId: 'sm-1', name: 'a b.txt', size: bytes.length });
    expect(h.calls.filter((c) => c.method === 'files:uploadChunk').map((c) => c.payload.offset)).toEqual([0, UPLOAD_CHUNK_BYTES, UPLOAD_CHUNK_BYTES * 2]);
    for (const c of h.calls) expect(c.payload.sessionManagerId).toBe('sm-1');
    // Base64 of a chunk plus its frame fits a device's 256 KB frame bound.
    for (const c of h.calls.filter((c) => c.method === 'files:uploadChunk')) expect(JSON.stringify(c).length).toBeLessThan(256 * 1024);
    const joined = new Uint8Array(h.received.reduce((n, r) => n + r.length, 0));
    h.received.reduce((at, r) => (joined.set(r, at), at + r.length), 0);
    expect(joined).toEqual(bytes);
  });

  it("passes on the host's refusal with its code, and gives up the upload", async () => {
    const h = host({ refuse: { 'files:uploadChunk': { message: 'out of order', code: 'disk-full' } } });
    const err = await attachToHost(new Blob([new Uint8Array(5)]), 'a', {}, h.tryRequest).catch((e) => e);
    expect(err).toBeInstanceOf(TransferError);
    expect(err.code).toBe('disk-full');
    expect(h.calls.at(-1)).toMatchObject({ method: 'files:uploadAbort', payload: { uploadId: 'u1' } });
  });
});

describe('attachToHost over a lost connection', () => {
  afterEach(() => vi.useRealTimers());

  const lost = { ok: false, error: { message: 'no answer', code: 'timeout' } };
  const refused = (code: string) => ({ ok: false, error: { message: code, code: 'backend', payload: { code } } });

  /** A host that keeps the bytes it took. `fault` may answer in its place, before or after it did the work. */
  function flaky(fault: (method: string, nth: number, work: () => unknown) => unknown) {
    const uploads = new Map<string, Uint8Array[]>();
    const seen: string[] = [];
    let ids = 0;
    const has = (id: unknown) => (uploads.get(id as string) ?? []).reduce((n, b) => n + b.length, 0);
    const tryRequest = (async (method: string, p: Record<string, unknown> = {}) => {
      const name = method.replace('files:upload', '');
      seen.push(name);
      const work = () => {
        if (name === 'Begin') {
          uploads.set(`u${++ids}`, []);
          return { ok: true, value: { uploadId: `u${ids}` } };
        }
        if (!uploads.has(p.uploadId as string)) return refused('unknown-upload');
        if (name === 'Status') return { ok: true, value: { received: has(p.uploadId) } };
        if (name === 'Chunk') {
          if (p.offset !== has(p.uploadId)) return refused('out-of-step');
          uploads.get(p.uploadId as string)!.push(base64ToBytes(p.data as string));
          return { ok: true, value: {} };
        }
        if (name === 'End') return { ok: true, value: { path: `/h/${p.uploadId}`, insert: `/h/${p.uploadId}` } };
        uploads.delete(p.uploadId as string);
        return { ok: true, value: {} };
      };
      return fault(name, seen.filter((m) => m === name).length, work) ?? work();
    }) as unknown as TryRequest;
    return { uploads, seen, has, tryRequest };
  }

  const file = new Blob([new Uint8Array(UPLOAD_CHUNK_BYTES * 2 + 1)]);
  const settle = async <T>(p: Promise<T>) => {
    const out = p.then((value) => ({ value, error: null }), (error) => ({ value: null, error }));
    // Reading a slice of a Blob is real I/O, which mock time does not move.
    let done = false;
    void out.then(() => { done = true; });
    while (!done) {
      await vi.advanceTimersByTimeAsync(1_000);
      await new Promise((r) => setImmediate(r));
    }
    return out;
  };
  const mockTime = () => vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });

  it('asks how far it is and goes on, when a chunk never arrived and when only its answer was lost', async () => {
    mockTime();
    for (const arrived of [false, true]) {
      const h = flaky((m, nth, work) => {
        if (m !== 'Chunk' || nth !== 2) return null;
        if (arrived) work();
        return lost;
      });
      const waiting: boolean[] = [];
      const { value } = await settle(attachToHost(file, 'a', {}, h.tryRequest, { onWaiting: (w) => waiting.push(w) }));
      expect(value?.path).toBe('/h/u1');
      expect(h.has('u1')).toBe(file.size);
      expect(waiting).toEqual([true, false]);
      expect(h.seen.filter((m) => m === 'Chunk')).toHaveLength(arrived ? 3 : 4);
    }
  });

  it('starts again on a host that has forgotten the upload', async () => {
    mockTime();
    let h!: ReturnType<typeof flaky>;
    h = flaky((m, nth) => {
      if (m === 'Chunk' && nth === 2) h.uploads.clear();
      return null;
    });
    const { value } = await settle(attachToHost(file, 'a', {}, h.tryRequest));
    expect(value?.path).toBe('/h/u2');
    expect(h.has('u2')).toBe(file.size);
  });

  it('says the connection was lost after a while, and goes on from there when asked again', async () => {
    mockTime();
    let down = false;
    let healed = false;
    const h = flaky((m, nth) => {
      if (!healed && m === 'Chunk' && nth === 2) down = true;
      return down ? lost : null;
    });
    const resume = { uploadId: null as string | null };
    const { error } = await settle(attachToHost(file, 'a', {}, h.tryRequest, { resume }));
    expect(error).toMatchObject({ code: 'connection-lost' });
    expect(resume.uploadId).toBe('u1');
    expect(h.seen).not.toContain('Abort');

    down = false;
    healed = true;
    h.seen.length = 0;
    const { value } = await settle(attachToHost(file, 'a', {}, h.tryRequest, { resume }));
    expect(value?.path).toBe('/h/u1');
    expect(h.seen).toEqual(['Status', 'Chunk', 'Chunk', 'End']);
  });

  it('stops when the file changed under it, and takes what arrived off the host', async () => {
    const h = flaky(() => null);
    const changed = { size: 5, slice: () => ({ arrayBuffer: () => Promise.reject(new DOMException('', 'NotReadableError')) }) } as unknown as Blob;
    await expect(attachToHost(changed, 'a', {}, h.tryRequest)).rejects.toMatchObject({ code: 'changed' });
    expect(h.uploads.size).toBe(0);
  });

  it('gives up an upload the host opened as it was cancelled', async () => {
    const stop = new AbortController();
    const h = flaky((m, _nth, work) => {
      if (m !== 'Begin') return null;
      stop.abort();
      return work();
    });
    await expect(attachToHost(file, 'a', {}, h.tryRequest, { signal: stop.signal })).rejects.toMatchObject({ code: 'cancelled' });
    expect(h.uploads.size).toBe(0);
  });

  it('stops at a cancel, also while it waits for the host', async () => {
    mockTime();
    const h = flaky((m) => (m === 'Chunk' ? lost : null));
    const stop = new AbortController();
    const { error } = await settle(attachToHost(file, 'a', {}, h.tryRequest, {
      signal: stop.signal, onWaiting: () => stop.abort(), resume: { uploadId: null }
    }));
    expect(error).toMatchObject({ code: 'cancelled' });
    expect(h.uploads.size).toBe(0);
  });
});

describe('insertTextFor', () => {
  it('puts each path as the host said, space-separated, with a space to type on after', () => {
    expect(insertTextFor([
      { path: '/a', insert: '/a', name: 'a', bytes: 1 },
      { path: '/b c', insert: "'/b c'", name: 'b', bytes: 1 }
    ])).toBe("/a '/b c' ");
    expect(insertTextFor([])).toBe('');
  });
});

describe('downloadFromHost', () => {
  it('asks the host to resolve a printed path once, then reads the resolved file slice by slice', async () => {
    const calls: Call[] = [];
    const tryRequest = (async (method: string, payload: Record<string, unknown> = {}) => {
      calls.push({ method, payload });
      const offset = payload.offset as number;
      const data = offset === 0 ? btoa('\x01\x02') : btoa('\x03');
      return { ok: true, value: { path: '/w/out/r.pdf', name: 'r.pdf', mimeType: 'application/pdf', offset, size: offset === 0 ? 2 : 1, totalSize: 3, data } };
    }) as unknown as TryRequest;

    const file = await downloadFromHost('out/r.pdf', { sessionManagerId: 'host:me@box:22' }, tryRequest, { processId: 'p1', maxBytes: 3 });

    expect(file.name).toBe('r.pdf');
    expect(file.path).toBe('/w/out/r.pdf');
    expect(new Uint8Array(await file.blob.arrayBuffer())).toEqual(new Uint8Array([1, 2, 3]));
    expect(file.blob.type).toBe('application/pdf');
    expect(calls[0].payload).toEqual({ sessionManagerId: 'host:me@box:22', path: 'out/r.pdf', offset: 0, processId: 'p1' });
    expect(calls[1].payload).toEqual({ sessionManagerId: 'host:me@box:22', path: '/w/out/r.pdf', offset: 2 });
  });

  it('passes on a refusal with its code', async () => {
    const tryRequest = (async () => ({ ok: false, error: { message: 'File not found: x', code: 'backend', payload: { code: 'not-found' } } })) as unknown as TryRequest;
    await expect(downloadFromHost('x', {}, tryRequest, { maxBytes: 10 })).rejects.toMatchObject({ code: 'not-found' });
  });

  it('holds no more than its caller allows, and never mixes two versions of a file', async () => {
    let asked = 0;
    const host = (sizes: number[]) => (async () => ({ ok: true, value: { path: '/x', name: 'x', totalSize: sizes[asked++], data: btoa('ab') } })) as unknown as TryRequest;
    await expect(downloadFromHost('x', {}, host([11]), { maxBytes: 10 })).rejects.toMatchObject({ code: 'too-large-to-show' });
    expect(asked).toBe(1);
    asked = 0;
    await expect(downloadFromHost('x', {}, host([4, 5]), { maxBytes: 10 })).rejects.toMatchObject({ code: 'changed' });
  });
});

describe('droppedFiles', () => {
  it('takes the files of a drop and counts the folders it leaves out', () => {
    const a = new File(['a'], 'a.txt');
    const dir = new File([], 'proj');
    const data = {
      files: [a, dir],
      items: [{ webkitGetAsEntry: () => ({ isDirectory: false }) }, { webkitGetAsEntry: () => ({ isDirectory: true }) }]
    } as unknown as DataTransfer;
    expect(droppedFiles(data)).toEqual({ files: [a], folders: 1 });
    expect(droppedFiles(null)).toEqual({ files: [], folders: 0 });
  });

  it('marks a drop a terminal took, so the pane around it leaves it alone', () => {
    const e = new Event('drop');
    expect(isClaimedDrop(e)).toBe(false);
    claimDrop(e);
    expect(isClaimedDrop(e)).toBe(true);
  });
});
