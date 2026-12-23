// @vitest-environment happy-dom
import { describe, expect, it, vi } from 'vitest';
import { downloadToDevice, LOST_AFTER_MS, START_WITHIN_MS, submitToFrame, type DeviceDownloadEnv } from './device-download';

const GB = 1024 ** 3;
type Reply = { status?: number; body?: unknown } | Error;

/** A web host that begins `big.iso` and then answers each status request with the next reply (the last one repeats). */
function host(statuses: Reply[], begin: Reply = { body: { id: 'dl_1', token: 'secret', name: 'big.iso', size: 9 * GB } }) {
  let clock = 0;
  let asked = 0;
  const calls: Array<{ path: string; body: Record<string, unknown> }> = [];
  const cleanUp = vi.fn();
  const answer = (r: Reply) => {
    if (r instanceof Error) throw r;
    return new Response(r.body === undefined ? null : JSON.stringify(r.body), { status: r.status ?? 200 });
  };
  const env: DeviceDownloadEnv = {
    fetch: vi.fn(async (path: string, init: RequestInit) => {
      calls.push({ path, body: JSON.parse(String(init.body)) });
      if (path.endsWith('/begin')) return answer(begin);
      if (path.endsWith('/status')) return answer(statuses[Math.min(asked++, statuses.length - 1)]);
      return new Response(null, { status: 204 });
    }),
    submit: vi.fn(() => cleanUp),
    wait: async (ms) => { clock += ms; },
    now: () => clock
  };
  return { env, calls, cleanUp, verbs: () => calls.map((c) => c.path.split('/').pop()) };
}
const at = (state: string, sent = 0, more = {}): Reply => ({ body: { state, sent, size: 9 * GB, ...more } });

describe('downloadToDevice', () => {
  it('hands a file far above 50 MB to the browser and says how far it is', async () => {
    const h = host([at('ready'), at('sending', 5 * GB), at('sent', 9 * GB)]);
    const progress = vi.fn();
    const got = await downloadToDevice({ path: 'big.iso', processId: 'p1', sessionManagerId: 'host:a' }, { onProgress: progress }, h.env);
    expect(got).toEqual({ name: 'big.iso', size: 9 * GB });
    expect(h.calls[0]).toEqual({ path: '/api/files/download/begin', body: { path: 'big.iso', processId: 'p1', sessionManagerId: 'host:a' } });
    expect(h.env.submit).toHaveBeenCalledExactlyOnceWith('/api/files/download/start', 'secret');
    expect(progress.mock.calls.map((c) => c[0])).toEqual([0, 5 * GB, 9 * GB]);
    // Its frame stays a while: the browser may still be writing.
    await vi.waitFor(() => expect(h.cleanUp).toHaveBeenCalledOnce());
    expect(h.env.now()).toBeGreaterThan(60_000);
  });

  it('cancels at the host', async () => {
    const h = host([at('sending', GB)]);
    const stop = new AbortController();
    const saving = downloadToDevice({ path: 'big.iso' }, { signal: stop.signal, onProgress: (sent) => { if (sent) stop.abort(); } }, h.env);
    await expect(saving).rejects.toMatchObject({ code: 'cancelled' });
    expect(h.calls.at(-1)).toEqual({ path: '/api/files/download/cancel', body: { id: 'dl_1' } });
    expect(h.cleanUp).toHaveBeenCalledOnce();
  });

  it('cancels at once while the host is still opening the file, and drops what it opens later', async () => {
    const h = host([]);
    let open: (r: Response) => void = () => {};
    const answer = h.env.fetch;
    h.env.fetch = (path, init) => path.endsWith('/begin') ? new Promise((done) => (open = done)) : answer(path, init);
    const stop = new AbortController();
    const saving = downloadToDevice({ path: 'big.iso' }, { signal: stop.signal }, h.env);
    stop.abort();
    await expect(saving).rejects.toMatchObject({ code: 'cancelled' });
    open(new Response(JSON.stringify({ id: 'dl_9', token: 't' })));
    await vi.waitFor(() => expect(h.calls).toEqual([{ path: '/api/files/download/cancel', body: { id: 'dl_9' } }]));
    expect(h.env.submit).not.toHaveBeenCalled();
  });

  it('cancels while a status request hangs', async () => {
    const h = host([]);
    const answer = h.env.fetch;
    const stop = new AbortController();
    h.env.fetch = (path, init) => {
      if (!path.endsWith('/status')) return answer(path, init);
      queueMicrotask(() => stop.abort());
      return new Promise((_, fail) => init.signal!.addEventListener('abort', () => fail(new Error('aborted'))));
    };
    await expect(downloadToDevice({ path: 'big.iso' }, { signal: stop.signal }, h.env)).rejects.toMatchObject({ code: 'cancelled' });
    expect(h.verbs().at(-1)).toBe('cancel');
  });

  it("tells the host's reason when it refuses, and when it stops half-way", async () => {
    const refused = host([], { status: 409, body: { error: 'refused', message: 'Not a regular file' } });
    await expect(downloadToDevice({ path: '/dev/zero' }, {}, refused.env)).rejects.toMatchObject({ message: 'Not a regular file' });
    expect(refused.env.submit).not.toHaveBeenCalled();
    const changed = host([at('failed', GB, { error: 'changed', message: 'The file changed.' })]);
    await expect(downloadToDevice({ path: 'x' }, {}, changed.env)).rejects.toMatchObject({ code: 'changed', message: 'The file changed.' });
  });

  it('says so when the browser never starts it', async () => {
    const h = host([at('ready')]);
    await expect(downloadToDevice({ path: 'x' }, {}, h.env)).rejects.toMatchObject({ code: 'not-started' });
    expect(h.env.now()).toBeGreaterThanOrEqual(START_WITHIN_MS);
    expect(h.verbs().at(-1)).toBe('cancel');
  });

  it('passes on that the file has grown since', async () => {
    const asOf = '2026-12-23T10:00:00+00:00';
    const h = host([at('sent', 9 * GB, { asOf })]);
    await expect(downloadToDevice({ path: 'live.log' }, {}, h.env)).resolves.toEqual({ name: 'big.iso', size: 9 * GB, asOf });
  });

  it('keeps asking over a short break or a renewed sign-in, and gives up on silence', async () => {
    const back = host([new Error('offline'), { status: 401, body: {} }, at('sent')]);
    await expect(downloadToDevice({ path: 'x' }, {}, back.env)).resolves.toMatchObject({ name: 'big.iso' });
    const gone = host([new Error('offline')]);
    await expect(downloadToDevice({ path: 'x' }, {}, gone.env)).rejects.toMatchObject({ code: 'disconnected' });
    expect(gone.env.now()).toBeGreaterThan(LOST_AFTER_MS);
  });

  it('puts the token in a form body, never in a URL', () => {
    let posted: HTMLFormElement | null = null;
    const submit = vi.spyOn(HTMLFormElement.prototype, 'submit').mockImplementation(function (this: HTMLFormElement) { posted = this; });
    const cleanUp = submitToFrame('/api/files/download/start', 'secret');
    const frame = document.querySelector('iframe')!;
    expect(posted!.method).toBe('post');
    expect(posted!.action).not.toContain('secret');
    expect(posted!.target).toBe(frame.name);
    expect(posted!.querySelector('input')!.value).toBe('secret');
    cleanUp();
    expect(document.querySelector('iframe')).toBeNull();
    submit.mockRestore();
  });
});
