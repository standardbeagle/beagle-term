// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from 'vitest';

const tryRequest = vi.hoisted(() => vi.fn());
vi.mock('./rpc', async (orig) => ({ ...(await orig<typeof import('./rpc')>()), tryRequest }));

import { withEffectRoot } from '$lib/utils/effect-root.svelte';
import { projectRegistry } from './project-registry.svelte';
import { projectsStore } from './projects.svelte';
import { sessionManagerStore } from './session-manager.svelte';

const HOST = 'me@box:22';

afterEach(() => vi.restoreAllMocks());

describe('a store of the whole window, made on first use', () => {
  it('goes on updating after the component that first used it is gone', async () => {
    tryRequest.mockResolvedValue({ ok: false, error: { code: 'backend', message: 'unreachable' } });
    vi.spyOn(sessionManagerStore, 'managersOn').mockReturnValue([{ id: 'sm-box', state: 'connected', connectionKey: HOST }] as never);
    const component = withEffectRoot(() => projectsStore());
    expect(JSON.stringify(component.value.view)).not.toContain('orchard');
    component.dispose();

    tryRequest.mockResolvedValueOnce({ ok: true, value: { projects: [{ key: 'folder:/w/orchard', name: 'orchard', pinned: true, checkouts: [] }] } });
    await projectRegistry.refresh('sm-box', HOST);
    expect(projectRegistry.all.map((p) => p.name)).toContain('orchard');
    expect(JSON.stringify(projectsStore().view)).toContain('orchard');
  });
});
