import { afterEach, describe, expect, it, vi } from 'vitest';
import { createFileTransfer, transferRefusalText } from './file-transfer.svelte';
import { TransferError } from '$lib/utils/host-file-transfer';
import type { MobileTransport } from './transport';
import { onUpdateHoldsReleased, updateHolds } from './update-holds';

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

  describe('a file that is there and not typed yet', () => {
    /** The uploads end at once, but a slice of a file in `held` waits for its answer; so do saves, and what the prompt says is `typing`. */
    function setup(typing: (text: string, onTyped: () => void) => Promise<boolean> = async (_t, onTyped) => { onTyped(); return true; }) {
      const names = new Map<string, string>();
      const held = new Map<string, (() => void) | null>();
      let ids = 0;
      const t = {
        request: async (method: string, payload: Record<string, unknown> = {}) => {
          const id = String(payload.uploadId ?? `u${++ids}`);
          if (method === 'files:uploadBegin') names.set(id, String(payload.name));
          const name = names.get(id)!;
          if (method === 'files:uploadChunk' && held.has(name)) await new Promise<void>((go) => held.set(name, go));
          return { ok: true, value: method === 'files:uploadBegin' ? { uploadId: id } : method === 'files:uploadEnd' ? { path: `/up/${name}`, insert: `/up/${name}` } : {} };
        }
      } as unknown as MobileTransport;
      const type = vi.fn(typing);
      let progress = () => {};
      let saved = () => {};
      let lost = () => {};
      const save = (_file: unknown, options?: { onProgress?: (sent: number, total: number, name: string) => void }) => new Promise<{ name: string; size: number }>((done, fail) => {
        progress = () => options?.onProgress?.(1, 2, 'big.iso');
        saved = () => done({ name: 'big.iso', size: 2 });
        lost = () => fail(new Error('No answer.'));
      });
      const anyway: { now: Promise<void> | null } = { now: null };
      const files = createFileTransfer(t, () => ({ processId: 'p1', sessionManagerId: null }), () => ['files'], { type, save, typingAnyway: () => anyway.now });
      const waits = (name: string) => vi.waitFor(() => expect(held.get(name)).toBeTruthy());
      return { files, type, held, waits, anyway, typed: () => type.mock.calls.map((c) => c[0]), progress: () => progress(), saved: () => saved(), lost: () => lost() };
    }
    const one = (name: string) => [new File(['abc'], name)];

    it('goes with a file chosen before the cancel is answered', async () => {
      const { files, held, waits, typed } = setup();
      held.set('b', null);
      const first = files.attach([...one('a'), ...one('b')]);
      await waits('b');
      files.status!.cancel!();
      const next = files.attach(one('c'));
      held.get('b')!();
      expect(await first).toBe(false);
      expect(await next).toBe(true);
      expect(typed()).toEqual(['/up/a /up/c ']);
    });

    it('goes with the next file when its own path was refused, and an update waits for it', async () => {
      const before = updateHolds();
      const { files, type, typed } = setup();
      type.mockResolvedValueOnce(false);
      expect(await files.attach(one('a'))).toBe(false);
      expect(updateHolds()).toBe(before + 1);
      expect(await files.attach(one('b'))).toBe(true);
      expect(typed()).toEqual(['/up/a ', '/up/a /up/b ']);
      expect(updateHolds()).toBe(before);
    });

    it('stays on the line when the next one was typed before it was refused', async () => {
      const answers: Array<(typed: boolean) => void> = [];
      const { files } = setup((_t, onTyped) => new Promise((done) => answers.push((typed) => { if (typed) onTyped(); done(typed); })));
      const first = files.attach(one('a'));
      await vi.waitFor(() => expect(answers).toHaveLength(1));
      const second = files.attach(one('b'));
      await vi.waitFor(() => expect(answers).toHaveLength(2));
      answers[1](true);
      expect(await second).toBe(true);
      answers[0](false);
      expect(await first).toBe(false);
      expect(files.status).toMatchObject({ kind: 'error', paths: ['/up/a'], typePaths: expect.any(Function) });
      files.dismiss();
    });

    it('is not typed again by the next send when "Type anyway" is on its way', async () => {
      let late = () => {};
      const { files, type, held, waits, typed, anyway } = setup();
      type.mockImplementationOnce(async (_t, onTyped) => { late = onTyped; return false; });
      await files.attach(one('a'));
      held.set('b', null);
      const next = files.attach(one('b'));
      await waits('b');
      let answered = () => {};
      anyway.now = new Promise((r) => { answered = r; });
      held.get('b')!();
      await vi.waitFor(() => expect(files.status?.text).toBe('Typing…'));
      expect(typed()).toEqual(['/up/a ']);
      late();
      anyway.now = null;
      answered();
      expect(await next).toBe(true);
      expect(typed()).toEqual(['/up/a ', '/up/b ']);
    });

    it('is offered no more on another line once "Type anyway" has typed it', async () => {
      let late = () => {};
      const { files, type, held, waits } = setup();
      type.mockImplementationOnce(async (_t, onTyped) => { late = onTyped; return false; });
      await files.attach(one('a'));
      held.set('b', null);
      const next = files.attach(one('b'));
      await waits('b');
      files.status!.cancel!();
      held.get('b')!();
      await next;
      expect(files.status).toMatchObject({ text: 'Cancelled. Already on the computer:', paths: ['/up/a'] });
      late();
      expect(files.status).toEqual({ kind: 'done', text: 'Cancelled.' });
    });

    it('a save that failed meanwhile is said once the line is put away', async () => {
      const { files, type, lost } = setup();
      const saving = files.download('big.iso');
      type.mockResolvedValueOnce(false);
      await files.attach(one('a'));
      lost();
      expect(await saving).toBe(false);
      expect(files.status).toMatchObject({ paths: ['/up/a'] });
      files.dismiss();
      expect(files.status).toMatchObject({ kind: 'error', text: 'big.iso was not saved. No answer.' });
    });

    it('stays on the line while a save goes on', async () => {
      const { files, type, progress, saved } = setup();
      const saving = files.download('big.iso');
      type.mockResolvedValueOnce(false);
      await files.attach(one('a'));
      progress();
      expect(files.status).toMatchObject({ paths: ['/up/a'], typePaths: expect.any(Function) });
      saved();
      await saving;
      expect(files.status).toMatchObject({ paths: ['/up/a'], typePaths: expect.any(Function) });
      files.dismiss();
    });

    it('is typed once when another file is chosen while a save goes on, and that send can be cancelled when the save ends', async () => {
      const { files, type, held, waits, typed, saved } = setup();
      const saving = files.download('big.iso');
      type.mockResolvedValueOnce(false);
      await files.attach(one('a'));
      held.set('b', null);
      const next = files.attach(one('b'));
      expect(files.status).toMatchObject({ kind: 'busy', text: 'Sending b (2 of 2)…' });
      expect(files.status!.typePaths).toBeUndefined();
      await waits('b');
      saved();
      await saving;
      expect(files.status).toMatchObject({ text: 'Sending b (2 of 2)…', cancel: expect.any(Function) });
      held.get('b')!();
      expect(await next).toBe(true);
      expect(typed()).toEqual(['/up/a ', '/up/a /up/b ']);
    });

    it('no update starts between a file and its path, also when a save has just ended', async () => {
      expect(updateHolds()).toBe(0);
      const order: string[] = [];
      const unhear = onUpdateHoldsReleased(() => order.push('released'));
      const { files, held, waits, saved } = setup(async (_t, onTyped) => { await Promise.resolve(); order.push('typed'); onTyped(); return true; });
      held.set('a', null);
      const saving = files.download('big.iso');
      const sending = files.attach(one('a'));
      await waits('a');
      saved();
      await saving;
      held.get('a')!();
      await sending;
      unhear();
      expect(order).toEqual(['typed', 'released']);
    });

    it('holds no update once the terminal is closed', async () => {
      const before = updateHolds();
      const { files, type } = setup();
      type.mockResolvedValueOnce(false);
      await files.attach(one('a'));
      files.close();
      expect(updateHolds()).toBe(before);
    });
  });

  it('words a refusal for the phone', () => {
    expect(transferRefusalText(new TransferError('x', 'too-large'))).toContain('50 MB');
    expect(transferRefusalText(new TransferError('x', 'not-found'))).toContain('no such file');
    expect(transferRefusalText(new TransferError('Something else', 'other'))).toBe('Something else');
  });
});
