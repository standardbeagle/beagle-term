import { describe, it, expect, vi, beforeEach } from 'vitest';

/**
 * A layout write that did not land must be heard in the window that made the change. The backend
 * answers a correlated layout command with `{method}:error`; a failure used to reach nobody and
 * the window kept showing a layout the database did not hold.
 */

const { tryRequest, showToast } = vi.hoisted(() => ({ tryRequest: vi.fn(), showToast: vi.fn() }));
vi.mock('./rpc', () => ({ tryRequest }));
vi.mock('./notifications.svelte', () => ({ notificationStore: { record: () => ({}), showToast } }));

import { sendLayoutCommand } from './layout-commands';

const flush = () => new Promise((r) => setTimeout(r, 0));

beforeEach(() => {
  tryRequest.mockReset();
  showToast.mockReset();
});

describe('sendLayoutCommand', () => {
  it('sends through the correlated request layer with the payload as given', async () => {
    tryRequest.mockResolvedValue({ ok: true, value: {} });
    sendLayoutCommand('desktop:rename', { id: 'd1', name: 'Work' });
    await flush();
    expect(tryRequest).toHaveBeenCalledWith('desktop:rename', expect.objectContaining({ id: 'd1', name: 'Work' }));
    expect(showToast).not.toHaveBeenCalled();
  });

  it('toasts when the backend says the write failed', async () => {
    tryRequest.mockResolvedValue({
      ok: false, error: { code: 'backend', message: 'The desktop layout could not be saved' }
    });
    sendLayoutCommand('desktop:addProcess', { desktopId: 'd1', process: { id: 'p1' } });
    await flush();
    expect(showToast).toHaveBeenCalledTimes(1);
    expect(showToast.mock.calls[0][1]).toContain('The desktop layout could not be saved');
  });

  it('says what was refused and why', async () => {
    tryRequest.mockResolvedValue({ ok: false, error: { code: 'backend', message: 'The command line is too long to keep' } });
    sendLayoutCommand('desktop:addProcess', { desktopId: 'd1', process: { id: 'p1', name: 'pwsh' } });
    sendLayoutCommand('desktop:recordAttachment', { desktopId: 'd1', id: 't1', kind: 'pty' });
    await flush();
    expect(showToast.mock.calls.map((c) => c[1])).toEqual([
      '“pwsh” was not saved. The command line is too long to keep. This change may be gone after a reload.',
      'Something open on this desktop was not saved. The command line is too long to keep. This change may be gone after a reload.'
    ]);
  });

  it('quotes only the beginning of a name that is a whole command line', async () => {
    tryRequest.mockResolvedValue({ ok: false, error: { code: 'backend', message: 'The desktop is full' } });
    sendLayoutCommand('desktop:addProcess', { desktopId: 'd1', process: { id: 'p1', name: 'deploy ' + 'x'.repeat(5000) } });
    await flush();
    expect(showToast.mock.calls[0][1]).toBe(`“deploy ${'x'.repeat(52)}…” was not saved. The desktop is full. This change may be gone after a reload.`);
  });

  it('hands a change to the caller when the desktop’s own host did not answer, and only then', async () => {
    const away = vi.fn();
    tryRequest.mockResolvedValueOnce({ ok: false, error: { code: 'backend', message: 'x', payload: { code: 'unreachable', host: 'me@box:22' } } });
    sendLayoutCommand('desktop:rename', { id: 'd1', name: 'A' }, away);
    await flush();
    expect(away).toHaveBeenCalledWith('me@box:22');
    expect(showToast).not.toHaveBeenCalled();
    tryRequest.mockResolvedValueOnce({ ok: false, error: { code: 'backend', message: 'x' } });
    sendLayoutCommand('desktop:rename', { id: 'd1', name: 'B' }, away);
    await flush();
    expect([away.mock.calls.length, showToast.mock.calls.length]).toEqual([1, 1]);
  });

  it('says nothing for a dropped link or a silent backend — the write is not known to have failed', async () => {
    tryRequest.mockResolvedValueOnce({ ok: false, error: { code: 'disconnected', message: 'x' } });
    tryRequest.mockResolvedValueOnce({ ok: false, error: { code: 'timeout', message: 'x' } });
    sendLayoutCommand('desktop:rename', { id: 'd1', name: 'A' });
    sendLayoutCommand('desktop:rename', { id: 'd1', name: 'B' });
    await flush();
    expect(showToast).not.toHaveBeenCalled();
  });
});
