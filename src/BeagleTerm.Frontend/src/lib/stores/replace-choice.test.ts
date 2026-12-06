import { describe, it, expect, vi, beforeEach } from 'vitest';

const h = vi.hoisted(() => ({
  previews: new Map<string, { preview: unknown; error?: string }>(),
  replaceOlderServers: vi.fn(),
  dismissOlderServer: vi.fn()
}));

vi.mock('./connection.svelte', () => ({
  connectionStore: {
    previewReplace: async (key: string) => h.previews.get(key) ?? { preview: null, error: 'no answer' },
    replaceOlderServers: (...a: unknown[]) => h.replaceOlderServers(...a),
    dismissOlderServer: (...a: unknown[]) => h.dismissOlderServer(...a)
  }
}));
vi.mock('$lib/utils/host-name', () => ({ hostLabelOf: (k: string) => k.replace(/^.*@|:22$/g, '') }));

import { replaceChoice } from './replace-choice.svelte';
import { parseReplacePreview } from '$lib/utils/server-replacement';

const busy = { preview: parseReplacePreview({ total: 4, working: 2, needsInput: 1, idle: 1, terminals: [] }) };
const empty = { preview: parseReplacePreview({ total: 0, terminals: [] }) };

beforeEach(() => {
  replaceChoice.reset();
  h.previews.clear();
  h.replaceOlderServers.mockClear();
  h.dismissOlderServer.mockClear();
});

describe('replaceChoice', () => {
  it('replaces at once, without asking, when nothing runs on any of the hosts', async () => {
    h.previews.set('u@a:22', empty);
    h.previews.set('u@b:22', empty);
    await replaceChoice.ask(['u@a:22', 'u@b:22']);
    expect(replaceChoice.hosts).toBeNull();
    expect(h.replaceOlderServers).toHaveBeenCalledWith([{ key: 'u@a:22', when: 'now' }, { key: 'u@b:22', when: 'now' }]);
  });

  it('asks when a host has live terminals, listing every host with its own preview', async () => {
    h.previews.set('u@hub:22', busy);
    h.previews.set('u@b3:22', empty);
    await replaceChoice.ask(['u@hub:22', 'u@b3:22', 'u@hub:22']);
    expect(h.replaceOlderServers).not.toHaveBeenCalled();
    expect(replaceChoice.hosts!.map((x) => [x.label, x.preview?.total])).toEqual([['hub', 4], ['b3', 0]]);
  });

  it('asks when a host could not be asked what runs on it — never assumed empty', async () => {
    await replaceChoice.ask(['u@gone:22']);
    expect(replaceChoice.hosts![0]).toMatchObject({ preview: null, error: 'no answer' });
  });

  it('Replace when idle applies per host: waits where something runs, replaces at once where nothing does', async () => {
    h.previews.set('u@hub:22', busy);
    h.previews.set('u@b3:22', empty);
    await replaceChoice.ask(['u@hub:22', 'u@b3:22']);
    replaceChoice.choose('idle');
    expect(h.replaceOlderServers).toHaveBeenCalledWith([{ key: 'u@hub:22', when: 'idle' }, { key: 'u@b3:22', when: 'now' }]);
    expect(replaceChoice.hosts).toBeNull();
  });

  it('Replace now and Keep older server apply to every host', async () => {
    h.previews.set('u@hub:22', busy);
    await replaceChoice.ask(['u@hub:22']);
    replaceChoice.choose('now');
    expect(h.replaceOlderServers).toHaveBeenCalledWith([{ key: 'u@hub:22', when: 'now' }]);

    await replaceChoice.ask(['u@hub:22']);
    replaceChoice.choose('keep');
    expect(h.dismissOlderServer).toHaveBeenCalledWith('u@hub:22');
    expect(h.replaceOlderServers).toHaveBeenCalledTimes(1);
  });

  it('closing does nothing at all', async () => {
    h.previews.set('u@hub:22', busy);
    await replaceChoice.ask(['u@hub:22']);
    replaceChoice.close();
    expect(replaceChoice.hosts).toBeNull();
    expect(h.replaceOlderServers).not.toHaveBeenCalled();
    expect(h.dismissOlderServer).not.toHaveBeenCalled();
  });
});
