import { beforeEach, describe, expect, it, vi } from 'vitest';

const h = vi.hoisted(() => ({ run: vi.fn(), tryRequest: vi.fn(), showToast: vi.fn() }));
vi.mock('$lib/stores/transfer.svelte', () => ({ transferStore: { run: h.run } }));
vi.mock('$lib/stores/rpc', () => ({ tryRequest: h.tryRequest }));
vi.mock('$lib/stores/notifications.svelte', () => ({ notificationStore: { showToast: h.showToast } }));

import { saveToComputer } from './save-local';

beforeEach(() => vi.resetAllMocks());

describe('saveToComputer', () => {
  it('saves a host file as a transfer into the Downloads folder, and says where it is', async () => {
    h.run.mockResolvedValue({ ok: true, transferId: 't', entry: {}, localPath: 'C:\\Users\\u\\Downloads\\big (1).iso' });
    expect(await saveToComputer({ path: '/w/big.iso' }, 'sm1')).toBe('big (1).iso is in C:\\Users\\u\\Downloads.');
    expect(h.run).toHaveBeenCalledWith('transfer:download', { path: '/w/big.iso', saveToDownloads: true, sessionManagerId: 'sm1' });
    expect(h.tryRequest).not.toHaveBeenCalled();
  });

  it('shows why it was not saved, in the app\'s words', async () => {
    h.run.mockResolvedValue({ ok: false, error: 'The file changed while it was being downloaded.' });
    expect(await saveToComputer({ path: '/w/log' })).toBeNull();
    expect(h.showToast).toHaveBeenCalledWith('Could not save', 'The file changed while it was being downloaded.', 'error');
  });

  it.each(['Cancelled', 'Transfer cancelled'])('says nothing about a save the user cancelled (%s)', async (error) => {
    h.run.mockResolvedValue({ ok: false, error });
    expect(await saveToComputer({ path: '/w/log' })).toBeNull();
    expect(h.showToast).not.toHaveBeenCalled();
  });

  it('sends an editor\'s unsaved text as it is', async () => {
    h.tryRequest.mockResolvedValue({ ok: true, value: { savedTo: '/home/u/Downloads/a.md', name: 'a.md', bytes: 2 } });
    expect(await saveToComputer({ text: 'hi', name: 'a.md' }, 'sm1')).toBe('a.md is in /home/u/Downloads.');
    expect(h.tryRequest).toHaveBeenCalledWith('files:saveLocal', { text: 'hi', name: 'a.md', sessionManagerId: 'sm1' }, expect.anything());
    expect(h.run).not.toHaveBeenCalled();
  });
});
