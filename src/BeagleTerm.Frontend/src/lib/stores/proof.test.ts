import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

type Answer = (hosts: unknown[]) => void;
const asked: Array<{ type: string; payload: Record<string, unknown>; answer: Answer }> = [];
const pushed = new Set<() => void>();
vi.mock('./rpc', () => ({
  tryRequest: (type: string, payload: Record<string, unknown>) =>
    new Promise((resolve) => asked.push({ type, payload, answer: (hosts) => resolve({ ok: true, value: { hosts } }) })),
}));
vi.mock('./messages', () => ({ on: (_type: string, heard: () => void) => { pushed.add(heard); return () => pushed.delete(heard); } }));
vi.mock('./page-use', () => ({ whileInUse: () => () => {} }));

const { proofStore } = await import('./proof.svelte');
const { resolveFormats, useFormats } = await import('$lib/utils/formats.svelte');

const host = (stage: string, more: object = {}) => ({ hostKey: 'local', result: { proofs: [{ id: 'bl_1', project: 'folder:/a', stage }], drafts: [], ...more } });
const settled = () => new Promise((resolve) => setTimeout(resolve));

beforeEach(() => { asked.length = 0; proofStore.resetForTests(); });
afterEach(() => useFormats(resolveFormats()));

describe('proofStore', () => {
  it('asks once more when something changed while it was being told', async () => {
    const stop = proofStore.start();
    for (const heard of pushed) heard();
    expect(asked).toHaveLength(1);
    asked[0].answer([host('open')]);
    await settled();
    expect(asked).toHaveLength(2);
    asked[1].answer([host('handedIn')]);
    await settled();
    expect(proofStore.of('local', 'bl_1')?.stage).toBe('handedIn');
    stop();
    expect(pushed.size).toBe(0);
  });

  it('can sum up a project whose work is not among what is listed, by the days of the reader', async () => {
    const stop = proofStore.start();
    asked[0].answer([host('open', { projects: ['folder:/b'] }), { ...host('open'), hostKey: 'old' }]);
    await settled();
    // The page knows a folder by its host too; the host is asked with its own key.
    expect(proofStore.summariesOf('folder:local|/b')).toEqual([{ hostKey: 'local', project: 'folder:/b', drafts: [] }]);
    expect(proofStore.summariesOf('folder:local|/a')).toEqual([]);
    expect(proofStore.summariesOf('folder:elsewhere|/b')).toEqual([]);
    useFormats({ locale: 'en-US', timeZone: 'Asia/Kolkata', hourCycle: 'h23', firstDay: 1 });
    void proofStore.summarize('local', 'folder:/b', Date.parse('2026-12-31T18:30:00Z'), Date.parse('2027-01-01T18:30:00Z'));
    expect(asked[1]).toMatchObject({ type: 'proof:write', payload: { hostKey: 'local', project: 'folder:/b', from: '2027-01-01T00:00:00.000+05:30', to: '2027-01-02T00:00:00.000+05:30' } });
    stop();
  });
});
