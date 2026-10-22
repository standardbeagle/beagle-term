import { describe, it, expect, vi, beforeEach } from 'vitest';

const { mockTry } = vi.hoisted(() => ({ mockTry: vi.fn() }));
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => mockTry(...a) }));

import { workspaceHome } from './workspace-home.svelte';

beforeEach(() => mockTry.mockReset());

describe('workspaceHome', () => {
  it('lists workspaces from the chosen host', async () => {
    mockTry.mockResolvedValue({ ok: true, value: { workspaces: [{ workspaceId: 'w', name: 'Work', version: 2 }] } });
    const r = await workspaceHome.list('sm-1');
    expect(mockTry).toHaveBeenCalledWith('slice:workspaces', { sessionManagerId: 'sm-1' });
    expect(r).toEqual({ ok: true, value: [{ workspaceId: 'w', name: 'Work', version: 2 }] });
  });

  it('passes a failure through unchanged', async () => {
    const error = new Error('x');
    mockTry.mockResolvedValue({ ok: false, error });
    expect(await workspaceHome.list('sm-1')).toEqual({ ok: false, error });
  });

  it('publishes and opens by workspace id on the named host', async () => {
    mockTry.mockResolvedValue({ ok: true, value: {} });
    await workspaceHome.publish('sm-1', 'w', 'Work');
    await workspaceHome.open('sm-1', 'w');
    expect(mockTry).toHaveBeenNthCalledWith(1, 'home:publish', { sessionManagerId: 'sm-1', workspaceId: 'w', name: 'Work' });
    expect(mockTry).toHaveBeenNthCalledWith(2, 'home:open', { sessionManagerId: 'sm-1', workspaceId: 'w' });
  });
});
