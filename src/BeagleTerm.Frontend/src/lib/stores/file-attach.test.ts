import { describe, expect, it, vi } from 'vitest';

vi.mock('$lib/stores/rpc', () => ({ tryRequest: vi.fn() }));
vi.mock('$lib/stores/notifications.svelte', () => ({ notificationStore: { record: () => ({}), showToast: vi.fn() } }));

import { appendToInput, attachFilesText, type FileAttachDeps } from './file-attach';
import type { TryRequest } from '$lib/utils/host-file-transfer';

function deps(fail?: string): FileAttachDeps & { methods: string[] } {
  const methods: string[] = [];
  let n = 0;
  const tryRequest = (async (method: string, payload: Record<string, unknown> = {}) => {
    methods.push(`${method}:${payload.sessionManagerId}`);
    if (fail && method === 'files:uploadBegin' && payload.name === fail) {
      return { ok: false, error: { message: 'The file is larger than the 50 MB limit', code: 'backend', payload: { code: 'too-large' } } };
    }
    if (method === 'files:uploadBegin') return { ok: true, value: { uploadId: `u${++n}` } };
    if (method === 'files:uploadEnd') return { ok: true, value: { path: `/h/${payload.uploadId}`, insert: `/h/${payload.uploadId}` } };
    return { ok: true, value: {} };
  }) as unknown as TryRequest;
  return { tryRequest, notify: vi.fn(), methods };
}

const pdf = new File([new Uint8Array([1, 2, 3])], 'report.pdf', { type: 'application/pdf' });
const png = new File([new Uint8Array([4])], 'shot.png', { type: 'image/png' });

describe('attachFilesText', () => {
  it("puts any file on the terminal's host and returns the text to insert for it", async () => {
    const d = deps();
    expect(await attachFilesText([pdf, png], 'sm-wsl', {}, d)).toBe('/h/u1 /h/u2 ');
    expect(d.methods.every((m) => m.endsWith(':sm-wsl'))).toBe(true);
    expect(d.notify).not.toHaveBeenCalled();
  });

  it('refuses without a session manager rather than putting the file on some other host', async () => {
    const d = deps();
    expect(await attachFilesText([pdf], undefined, {}, d)).toBeNull();
    expect(d.methods).toEqual([]);
    expect(d.notify).toHaveBeenCalledOnce();
  });

  it('reports a file the host refused and still attaches the rest', async () => {
    const d = deps('report.pdf');
    expect(await attachFilesText([pdf, png], 'sm', {}, d)).toBe('/h/u1 ');
    expect(d.notify).toHaveBeenCalledWith('Could not attach a file', 'report.pdf: The file is larger than the 50 MB limit');
  });

  it('says dropped folders were left out', async () => {
    const d = deps();
    expect(await attachFilesText([], 'sm', { folders: 1 }, d)).toBeNull();
    expect(d.notify).toHaveBeenCalledWith('Folders are not attached', expect.stringContaining('directory listing'));
  });
});

describe('appendToInput', () => {
  it('adds the text as an argument of its own', () => {
    expect(appendToInput('', '/a ')).toBe('/a ');
    expect(appendToInput('cat', '/a ')).toBe('cat /a ');
    expect(appendToInput('cat ', '/a ')).toBe('cat /a ');
  });
});
