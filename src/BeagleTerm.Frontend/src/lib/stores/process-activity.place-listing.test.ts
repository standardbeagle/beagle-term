import { describe, it, expect, beforeEach, vi } from 'vitest';

const h = vi.hoisted(() => ({ rows: [] as Array<Record<string, unknown>> }));
vi.mock('./rpc', () => ({
  tryRequest: vi.fn(async () => ({ ok: true, value: { processes: h.rows } }))
}));

import { processActivity } from './process-activity.svelte';

describe('processActivity place from the listing', () => {
  beforeEach(() => { processActivity.reset(); h.rows = []; });

  it('a listed terminal in no project and no folder has a settled place, not a pending one', async () => {
    // The wire omits nulls: "no project, no folder" is a row with neither key.
    h.rows = [{ processId: 'p1', state: 'idle', name: 'pwsh', nameSource: 'command' }];
    expect(processActivity.placeOf('p1')).toBeUndefined();
    expect(processActivity.placesPending()).toBe(true);
    await processActivity.seed('sm1');
    expect(processActivity.placeOf('p1')).toEqual({ project: null, folder: null });
    expect(processActivity.placesPending()).toBe(false);
  });

  it('a listing is the whole truth about the branch: one it does not name is gone', async () => {
    processActivity.apply({ processId: 'p1', state: 'idle', project: { key: 'k', name: 'acme', branch: 'main' }, folder: null });
    h.rows = [{ processId: 'p1', state: 'idle', project: { key: 'k', name: 'acme' } }];
    await processActivity.seed('sm1');
    expect(processActivity.placeOf('p1')?.project).toEqual({ key: 'k', name: 'acme', branch: null });
  });
});
