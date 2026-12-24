import { beforeEach, describe, expect, it, vi } from 'vitest';

const { tryRequest } = vi.hoisted(() => ({ tryRequest: vi.fn() }));
vi.mock('./rpc', () => ({ tryRequest }));
vi.mock('./session-manager.svelte', () => ({ sessionManagerStore: { getCwd: () => undefined } }));

import { resolveAgentStartDir } from './agent-start-dir';

describe('where an agent starts', () => {
  beforeEach(() => tryRequest.mockReset());

  it('shows the refusal of a host that only runs commands, even for an absolute path', async () => {
    tryRequest.mockResolvedValue({
      ok: false, error: { message: 'srv01 only runs commands', payload: { code: 'host-work-unavailable' } }
    });
    expect(await resolveAgentStartDir('sm-1', 'C:\\app')).toEqual({ ok: false, error: 'srv01 only runs commands' });
  });

  it('still takes an absolute path when the host is too old to answer', async () => {
    tryRequest.mockResolvedValue({ ok: false, error: { message: 'no such method' } });
    expect(await resolveAgentStartDir('sm-1', '/srv/app')).toEqual({ ok: true, cwd: '/srv/app' });
  });
});
