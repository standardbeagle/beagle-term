import { describe, expect, it, vi } from 'vitest';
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
    const type = vi.fn(async () => true);
    const files = createFileTransfer(t, () => ({ processId: 'p1', sessionManagerId: 'host:me@box:22' }), () => ['observe', 'respond', 'files'], { type });

    expect(await files.attach([file])).toBe(true);
    expect(type).toHaveBeenCalledWith('/home/me/pasted-files/x/a.txt ');
    expect(calls.every((c) => c.payload.sessionManagerId === 'host:me@box:22')).toBe(true);
    // Typing is never a files:* request: it is the view's screen:input, held to the typing rules.
    expect(calls.map((c) => c.method)).not.toContain('screen:input');
    expect(files.status).toMatchObject({ kind: 'done', paths: ['/home/me/pasted-files/x/a.txt'] });
  });

  it('says where the file is when typing its path was refused', async () => {
    const { t } = transport(okHost);
    const files = createFileTransfer(t, () => ({ processId: 'p1', sessionManagerId: null }), () => ['files'], { type: async () => false });
    expect(await files.attach([file])).toBe(false);
    expect(files.status).toMatchObject({ kind: 'error', paths: ['/home/me/pasted-files/x/a.txt'] });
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
    const save = vi.fn();
    const files = createFileTransfer(t, () => ({ processId: 'p1', sessionManagerId: null }), () => ['files'], { type: async () => true, save });
    expect(await files.download(' a.txt ')).toBe(true);
    expect(calls[0]).toEqual({ method: 'files:download', payload: { path: 'a.txt', offset: 0, processId: 'p1' } });
    expect(save).toHaveBeenCalledWith(expect.any(Blob), 'a.txt');
    expect(files.status).toMatchObject({ kind: 'done', paths: ['/w/a.txt'] });
  });

  it('words a refusal for the phone', () => {
    expect(transferRefusalText(new TransferError('x', 'too-large'))).toContain('50 MB');
    expect(transferRefusalText(new TransferError('x', 'not-found'))).toContain('no such file');
    expect(transferRefusalText(new TransferError('Something else', 'other'))).toBe('Something else');
  });
});
