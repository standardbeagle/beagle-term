import { describe, it, expect, vi, beforeEach } from 'vitest';

const tryRequest = vi.fn();
const createPtyProcess = vi.fn();
let managers: Array<{ id: string; state: string }> = [];
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => tryRequest(...a) }));
vi.mock('./desktop.svelte', () => ({
  desktopStore: { activeDesktopId: 'd1', createPtyProcess: (...a: unknown[]) => createPtyProcess(...a) }
}));
vi.mock('./session-manager.svelte', () => ({
  sessionManagerStore: { managersOn: () => managers, getSessionManager: () => undefined }
}));
vi.mock('./messages', () => ({ on: () => () => {}, onConnectionChange: () => () => {}, send: vi.fn() }));
vi.mock('./status-commands.svelte', () => ({ statusCommands: { loaded: true, list: [], whenLoaded: async () => {} } }));
vi.mock('./status-items.svelte', () => ({ statusItemsStore: {} }));
vi.mock('./settings-dialog.svelte', () => ({ settingsDialog: { open: vi.fn() } }));
vi.mock('$lib/utils/rail-open', () => ({ openNode: vi.fn() }));

import { clickStatusItem } from './status-items-wiring';
import { planView } from './plan-view.svelte';
import type { HostedStatusItem } from '$lib/utils/status-items';

const item = { clickAction: 'run', click: 'gs -s', key: 'git', hostKey: 'local' } as unknown as HostedStatusItem;
const ENDED = { ok: false, error: { payload: { code: 'session-manager-gone' } } };

beforeEach(() => {
  tryRequest.mockReset();
  createPtyProcess.mockReset();
});

// A replaced server's session is still listed on the page, ahead of the one its tab connected to since.
describe('a status item that runs a line on its host', () => {
  it('is read by a session the host still holds, past one that has ended', async () => {
    managers = [{ id: 'sm-old', state: 'connected' }, { id: 'sm-new', state: 'connected' }];
    tryRequest.mockImplementation(async (_t: string, p: { sessionManagerId: string }) =>
      p.sessionManagerId === 'sm-new' ? { ok: true, value: { argv: ['git', 'status', '-s'] } } : ENDED);
    expect(await clickStatusItem(item)).toBeNull();
    expect(createPtyProcess).toHaveBeenCalledWith('d1', 'git', ['status', '-s'], undefined, expect.anything());
  });

  it('runs its own words when the host holds no session any more', async () => {
    managers = [{ id: 'sm-old', state: 'connected' }];
    tryRequest.mockResolvedValue(ENDED);
    expect(await clickStatusItem(item)).toBeNull();
    expect(createPtyProcess).toHaveBeenCalledWith('d1', 'gs', ['-s'], undefined, expect.anything());
  });

  it('takes the planning page away, which would hide the terminal it opens', async () => {
    managers = [];
    planView.open('overview');
    expect(await clickStatusItem(item)).toBeNull();
    expect(createPtyProcess).toHaveBeenCalledOnce();
    expect(planView.isOpen).toBe(false);
  });
});
