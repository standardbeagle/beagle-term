import { describe, expect, it, vi } from 'vitest';

vi.mock('$lib/stores/rpc', () => ({ request: vi.fn() }));
vi.mock('$lib/stores/notifications.svelte', () => ({ notificationStore: { record: () => ({}), showToast: vi.fn() } }));

import { imagePasteText, type ImagePasteDeps } from './image-paste';

const png = new File([new Uint8Array([1, 2, 3])], 'image.png', { type: 'image/png' });

function deps(save: ImagePasteDeps['save']) {
  return { save: vi.fn(save), notify: vi.fn() };
}

describe('imagePasteText', () => {
  it("stores the image on the terminal's host and returns its path to paste", async () => {
    const d = deps(async () => ({ path: '/home/me/pasted-images/paste-1.png' }));
    expect(await imagePasteText(png, 'sm-wsl', d)).toBe('/home/me/pasted-images/paste-1.png');
    expect(d.save).toHaveBeenCalledWith({ sessionManagerId: 'sm-wsl', data: btoa('\x01\x02\x03'), mimeType: 'image/png' });
    expect(d.notify).not.toHaveBeenCalled();
  });

  it('quotes a returned path that holds a space', async () => {
    const d = deps(async () => ({ path: 'C:\\Users\\Jo Smith\\paste-1.png' }));
    expect(await imagePasteText(png, 'local', d)).toBe('"C:\\Users\\Jo Smith\\paste-1.png"');
  });

  it('refuses without a session manager rather than storing the image on some other host', async () => {
    const d = deps(async () => ({ path: 'x' }));
    expect(await imagePasteText(png, undefined, d)).toBeNull();
    expect(d.save).not.toHaveBeenCalled();
    expect(d.notify).toHaveBeenCalledOnce();
  });

  it('tells the user when the host refuses, and pastes nothing', async () => {
    const d = deps(async () => { throw new Error('The session server on this host is too old'); });
    expect(await imagePasteText(png, 'sm-ssh', d)).toBeNull();
    expect(d.notify).toHaveBeenCalledWith('Could not paste the image', 'The session server on this host is too old');
  });

  it('refuses an image over the host limit before sending it', async () => {
    const big = { size: 21 * 1024 * 1024, type: 'image/png' } as File;
    const d = deps(async () => ({ path: 'x' }));
    expect(await imagePasteText(big, 'sm', d)).toBeNull();
    expect(d.save).not.toHaveBeenCalled();
  });
});
