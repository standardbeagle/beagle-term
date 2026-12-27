import { afterEach, describe, expect, it, vi } from 'vitest';
import { createFileTransfer, transferRefusalText } from './file-transfer.svelte';
import { TransferError } from '$lib/utils/host-file-transfer';
import type { MobileTransport } from './transport';

function transport(handler: (method: string, payload: Record<string, unknown>) => unknown) {
  const calls: Array<{ method: string; payload: Record<string, unknown> }> = [];
  const t = {
    request: vi.fn(async (method: string, payload: Record<string, unknown> = {}) => {
      calls.push({ method, payload });
      const r = handler(method, payload);
      return r instanceof Error ? { ok: false, error: { message: r.message, code: 'backend', payload: { code: (r as TransferError).code } } } : { ok: true, value: r };
    })
  } as unknown as MobileTransport;
  return { t, calls };
}

const okHost = (method: string, payload: Record<string, unknown>) => {
  if (method === 'files:uploadBegin') return { uploadId: 'u1' };
  if (method === 'files:uploadEnd') return { path: '/home/me/pasted-files/x/a.txt', insert: '/home/me/pasted-files/x/a.txt' };
  if (method === 'files:download') return { path: '/w/a.txt', name: 'a.txt', mimeType: 'text/plain', offset: payload.offset, size: 2, totalSize: 2, data: btoa('hi') };
  return {};
};

const file = new File(['abc'], 'a.txt');

describe('mobile file transfer', () => {
  it("attaches: the file goes to the terminal's computer, then its path is TYPED through the view's own keys", async () => {
    const { t, calls } = transport(okHost);
    const type = vi.fn(async (_text: string, onTyped: () => void) => {
      onTyped();
      return true;
    });
    const files = createFileTransfer(t, () => ({ processId: 'p1', sessionManagerId: 'host:me@box:22' }), () => ['observe', 'respond', 'files'], { type });

    expect(await files.attach([file])).toBe(true);
    expect(type).toHaveBeenCalledWith('/home/me/pasted-files/x/a.txt ', expect.any(Function));
    expect(calls.every((c) => c.payload.sessionManagerId === 'host:me@box:22')).toBe(true);
    // Typing is never a files:* request: it is the view's screen:input, held to the typing rules.
    expect(calls.map((c) => c.method)).not.toContain('screen:input');
    expect(files.status).toMatchObject({ kind: 'done', paths: ['/home/me/pasted-files/x/a.txt'] });
  });

  it('says where the file is when typing its path was refused, and that it is typed once it is', async () => {
    let typedLater = () => {};
    const { t } = transport(okHost);
    const files = createFileTransfer(t, () => ({ processId: 'p1', sessionManagerId: null }), () => ['files'], {
      type: async (_text, onTyped) => {
        typedLater = onTyped;
        return false;
      }
    });
    expect(await files.attach([file])).toBe(false);
    expect(files.status).toMatchObject({ kind: 'error', paths: ['/home/me/pasted-files/x/a.txt'] });

    // "Type anyway" in the terminal: the path is at the prompt after all.
    typedLater();
    expect(files.status).toMatchObject({ kind: 'done', paths: ['/home/me/pasted-files/x/a.txt'] });

    // Another send took the place of "Type anyway": the path can still be typed, from its own line.
    await files.attach([file]);
    files.status!.typePaths!();
    expect(files.status).toMatchObject({ kind: 'busy' });
    typedLater();
    expect(files.status).toMatchObject({ kind: 'done' });
    await Promise.resolve();

    // Dismissed meanwhile: it does not come back.
    await files.attach([file]);
    files.dismiss();
    typedLater();
    expect(files.status).toBeNull();
  });

  it('does nothing without the Transfer files scope, and says how to turn it on', async () => {
    const { t, calls } = transport(okHost);
    const type = vi.fn(async () => true);
    const files = createFileTransfer(t, () => ({ processId: 'p1', sessionManagerId: null }), () => ['observe', 'respond'], { type });
    expect(await files.attach([file])).toBe(false);
    expect(await files.download('a.txt')).toBe(false);
    expect(calls).toEqual([]);
    expect(type).not.toHaveBeenCalled();
    expect(files.status?.text).toContain('Transfer files');
  });

  it('saves a file the terminal printed, resolved by its computer', async () => {
    const { t, calls } = transport(okHost);
    const save = vi.fn(async (_file: unknown, options?: { onProgress?: (sent: number, total: number, name: string) => void }) => {
      options?.onProgress?.(3 * 1024 ** 3, 6 * 1024 ** 3, 'a.txt');
      expect(files.status).toMatchObject({ kind: 'busy', text: expect.stringContaining('50%') });
      return { name: 'a.txt', size: 6 * 1024 ** 3 };
    });
    const files = createFileTransfer(t, () => ({ processId: 'p1', sessionManagerId: null }), () => ['files'], { type: async () => true, save });
    expect(await files.download(' a.txt ')).toBe(true);
    // Not over the socket: a page would hold the whole file.
    expect(calls).toEqual([]);
    expect(save).toHaveBeenCalledWith({ path: 'a.txt', processId: 'p1', sessionManagerId: null }, expect.anything());
    expect(files.status).toMatchObject({ kind: 'done', text: expect.stringContaining('a.txt') });
  });

  it('cancels a save from its status line', async () => {
    const { t } = transport(okHost);
    const save = (_file: unknown, options?: { signal?: AbortSignal }) =>
      new Promise<never>((_, fail) => options?.signal?.addEventListener('abort', () => fail(new TransferError('Cancelled', 'cancelled'))));
    const files = createFileTransfer(t, () => ({ processId: 'p1', sessionManagerId: null }), () => ['files'], { type: async () => true, save });
    const saving = files.download('a.txt');
    files.status!.cancel!();
    expect(await saving).toBe(false);
    expect(files.status).toMatchObject({ kind: 'done', text: 'Cancelled.' });
  });

  it('a second save leaves the first one running', async () => {
    const { t } = transport(okHost);
    const running: Array<{ done: (f: { name: string; size: number }) => void; signal?: AbortSignal }> = [];
    const save = (_file: unknown, options?: { signal?: AbortSignal }) =>
      new Promise<{ name: string; size: number }>((done) => running.push({ done, signal: options?.signal }));
    const files = createFileTransfer(t, () => ({ processId: 'p1', sessionManagerId: null }), () => ['files'], { type: async () => true, save });
    const first = files.download('a.iso');
    const second = files.download('b.iso');
    expect(running[0].signal?.aborted).toBe(false);
    running[0].done({ name: 'a.iso', size: 1 });
    expect(await first).toBe(true);
    expect(files.status).toMatchObject({ kind: 'busy', text: 'Getting b.iso…' });
    running[1].done({ name: 'b.iso', size: 1 });
    expect(await second).toBe(true);
    expect(files.status).toMatchObject({ kind: 'done' });
  });

  describe('a send that stops', () => {
    afterEach(() => vi.useRealTimers());

    /** A host that keeps each upload by its id; `refuse` may answer a request with an error first. */
    function host(refuse: (method: string, name: string) => TransferError | null = () => null) {
      const names = new Map<string, string>();
      const { t, calls } = transport((method, payload) => {
        const id = String(payload.uploadId ?? `u-${payload.name}`);
        if (method === 'files:uploadBegin') names.set(id, String(payload.name));
        const refused = refuse(method, names.get(id) ?? '');
        if (refused) return refused;
        if (method === 'files:uploadBegin') return { uploadId: id };
        if (method === 'files:uploadStatus') return { received: 0 };
        if (method === 'files:uploadEnd') return { path: `/up/${names.get(id)}`, insert: `/up/${names.get(id)}` };
        return {};
      });
      const type = vi.fn(async (_text: string, onTyped: () => void) => { onTyped(); return true; });
      const files = createFileTransfer(t, () => ({ processId: 'p1', sessionManagerId: null }), () => ['files'], { type });
      const begun = () => calls.filter((c) => c.method === 'files:uploadBegin').map((c) => c.payload.name);
      const aborted = () => calls.filter((c) => c.method === 'files:uploadAbort').map((c) => c.payload.uploadId);
      return { files, type, begun, aborted };
    }
    const named = (...names: string[]) => names.map((n) => new File(['abc'], n));

    it('says which file failed and what is there already, and Retry sends only the rest', async () => {
      let full = true;
      const { files, type, begun } = host((method, name) => method === 'files:uploadBegin' && name === 'b.txt' && full ? new TransferError('The disk is full.', 'disk-full') : null);
      expect(await files.attach(named('a.txt', 'b.txt', 'c.txt'))).toBe(false);
      expect(type).not.toHaveBeenCalled();
      expect(files.status).toMatchObject({ kind: 'error', text: 'b.txt and 1 more were not sent. The disk is full. Already on the computer:', paths: ['/up/a.txt'] });

      full = false;
      files.status!.retry!();
      await vi.waitFor(() => expect(files.status?.kind).toBe('done'));
      expect(type.mock.calls.map((c) => c[0])).toEqual(['/up/a.txt /up/b.txt /up/c.txt ']);
      expect(begun()).toEqual(['a.txt', 'b.txt', 'b.txt', 'c.txt']);
    });

    it('goes on with the same upload after a lost connection, and gives it up when dismissed', async () => {
      vi.useFakeTimers();
      let down = true;
      const { files, type, begun, aborted } = host((method) => down && method !== 'files:uploadBegin' ? new TransferError('No answer', 'timeout') : null);
      const first = files.attach(named('a.txt'));
      await vi.advanceTimersByTimeAsync(1);
      expect(files.status?.text).toBe('Waiting for the connection to send a.txt…');
      await vi.advanceTimersByTimeAsync(10 * 60_000);
      expect(await first).toBe(false);
      expect(files.status).toMatchObject({ kind: 'error', text: 'a.txt was not sent. The connection was lost. Retry goes on where it stopped.' });

      files.status!.retry!();
      await vi.advanceTimersByTimeAsync(10 * 60_000);
      down = false;
      files.status!.retry!();
      await vi.advanceTimersByTimeAsync(1);
      expect(files.status?.kind).toBe('done');
      expect(type).toHaveBeenCalledTimes(1);
      expect(begun()).toEqual(['a.txt']);
      expect(aborted()).toEqual([]);

      down = true;
      void files.attach(named('b.txt'));
      await vi.advanceTimersByTimeAsync(10 * 60_000);
      files.dismiss();
      expect(aborted()).toEqual(['u-b.txt']);
      expect(files.status).toBeNull();
    });

    it('can be cancelled, and types nothing by itself', async () => {
      const { files, type, aborted } = host((method, name) => {
        if (method === 'files:uploadChunk' && name === 'b.txt') files.status!.cancel!();
        return null;
      });
      expect(await files.attach(named('a.txt', 'b.txt'))).toBe(false);
      expect(files.status).toMatchObject({ kind: 'done', text: 'Cancelled. Already on the computer:', paths: ['/up/a.txt'] });
      expect(aborted()).toEqual(['u-b.txt']);
      expect(type).not.toHaveBeenCalled();
      files.status!.typePaths!();
      expect(type).toHaveBeenCalledWith('/up/a.txt ', expect.any(Function));
    });

    it('takes files chosen meanwhile into the same send', async () => {
      const { files, type } = host();
      const first = files.attach(named('a.txt'));
      const second = files.attach(named('b.txt'));
      expect(await Promise.all([first, second])).toEqual([true, true]);
      expect(type.mock.calls.map((c) => c[0])).toEqual(['/up/a.txt /up/b.txt ']);
    });
  });

  it('words a refusal for the phone', () => {
    expect(transferRefusalText(new TransferError('x', 'too-large'))).toContain('50 MB');
    expect(transferRefusalText(new TransferError('x', 'not-found'))).toContain('no such file');
    expect(transferRefusalText(new TransferError('Something else', 'other'))).toBe('Something else');
  });
});
