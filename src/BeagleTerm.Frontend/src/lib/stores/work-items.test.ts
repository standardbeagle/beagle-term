import { describe, it, expect, vi } from 'vitest';

const hosts = vi.hoisted(() => ({ list: [] as unknown[] }));
vi.mock('./unplaced.svelte', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./unplaced.svelte')>()),
  unplacedStore: { get hosts() { return hosts.list; } },
}));

import { gatherWork } from './work-items.svelte';
import type { Desktop } from '$lib/types/desktop';

describe('gatherWork', () => {
  it('leaves a service to its own line until it waits for the user', () => {
    const p = (processId: string, service: boolean, state: string) => ({ processId, service, state, command: 'run', args: [], usePty: true, startedAt: null });
    hosts.list = [{ key: 'local', uri: null, label: null, processes: [p('shell', false, 'idle'), p('steady', true, 'working'), p('asks', true, 'needs-input')] }];
    const desktop = { id: 'd', processes: [] } as unknown as Desktop;
    expect(gatherWork(desktop, [desktop]).entries.map((e) => e.item.ref)).toEqual(['shell', 'asks']);
  });
});
