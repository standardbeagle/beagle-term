import { describe, it, expect, vi, beforeEach } from 'vitest';

const tryRequest = vi.fn();
vi.mock('$lib/stores/rpc', () => ({ tryRequest: (...a: unknown[]) => tryRequest(...a) }));

import { pickLocalPaths } from './pick-local-paths';

describe('pickLocalPaths', () => {
  beforeEach(() => tryRequest.mockReset());

  it('asks for the kind and returns the chosen paths', async () => {
    tryRequest.mockResolvedValue({ ok: true, value: { paths: ['C:\\a.txt', 'C:\\dir'] } });
    expect(await pickLocalPaths('files')).toEqual({ ok: true, paths: ['C:\\a.txt', 'C:\\dir'] });
    expect(tryRequest).toHaveBeenCalledWith('dialog:pick', { kind: 'files' });
  });

  it('treats a cancel (empty list) as success with nothing chosen', async () => {
    tryRequest.mockResolvedValue({ ok: true, value: { paths: [] } });
    expect(await pickLocalPaths('folders')).toEqual({ ok: true, paths: [] });
  });

  it('drops anything that is not a non-empty string', async () => {
    tryRequest.mockResolvedValue({ ok: true, value: { paths: ['x', '', 4, null] } });
    expect(await pickLocalPaths('files')).toEqual({ ok: true, paths: ['x'] });
  });

  it('carries the backend reason when there is no picker', async () => {
    tryRequest.mockResolvedValue({ ok: false, error: { code: 'error', message: 'No window is available to show a file picker' } });
    expect(await pickLocalPaths('files')).toEqual({ ok: false, error: 'No window is available to show a file picker' });
  });
});
