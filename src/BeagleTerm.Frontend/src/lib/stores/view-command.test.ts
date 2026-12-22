import { beforeEach, describe, expect, it, vi } from 'vitest';

const { tryRequest } = vi.hoisted(() => ({ tryRequest: vi.fn() }));
vi.mock('./rpc', () => ({ tryRequest }));
vi.mock('./session-manager.svelte', () => ({
  sessionManagerStore: { getCwd: (id: string) => (id === 'sm-hub' ? '/srv/app' : undefined) }
}));
vi.mock('./viewer-host-lookup', () => ({ viewerHostLabel: (id: string | null) => (id === 'sm-hub' ? 'hub' : 'tablet') }));

import { missingFileLine } from './view-command';

const refused = (payload: unknown, code = 'backend') => ({ ok: false, error: { code, message: 'x', payload } });

beforeEach(() => tryRequest.mockReset());

describe('missingFileLine', () => {
  it('names the host and the whole path of a file that is not there', async () => {
    tryRequest.mockResolvedValue(refused({ exists: false, error: 'File not found' }));
    expect(await missingFileLine('docs/nope.md', 'sm-hub')).toBe('Not found on hub: /srv/app/docs/nope.md');
    expect(tryRequest.mock.calls[0][1]).toEqual({ path: 'docs/nope.md', sessionId: 'sm-hub' });
  });

  it('keeps the path as typed when the folder is not known', async () => {
    tryRequest.mockResolvedValue(refused({ exists: false, error: 'File not found' }));
    expect(await missingFileLine('nope.md', null)).toBe('Not found on tablet: nope.md');
  });

  it.each([
    ['the file is there', { ok: true, value: { exists: true } }],
    ['another refusal', refused({ exists: false, error: 'Not a regular file' })],
    ['no reason given', refused({ exists: false })],
    ['a host that does not answer', refused(undefined, 'timeout')]
  ])('leaves it to the viewer: %s', async (_name, outcome) => {
    tryRequest.mockResolvedValue(outcome);
    expect(await missingFileLine('a.md', 'sm-hub')).toBeNull();
  });
});
