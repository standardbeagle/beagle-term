import { describe, it, expect, vi, beforeEach } from 'vitest';

const h = vi.hoisted(() => ({
  sent: [] as Array<[string, Record<string, unknown>]>,
  answer: { ok: true } as unknown,
  hosts: [] as unknown[],
  route: undefined as string | undefined,
  managers: new Map<string, string>(),
  holds: new Set<string>(),
  ignored: [] as string[],
  known: new Set<string>(),
  changed: vi.fn()
}));
vi.mock('./rpc', () => ({ tryRequest: async (type: string, payload: Record<string, unknown>) => { h.sent.push([type, payload]); return h.answer; } }));
vi.mock('./process-activity.svelte', () => ({ processActivity: {
  clearHold: (id: string) => h.holds.delete(id),
  sessionManagerOf: (id: string) => h.managers.get(id),
  ignoredIds: () => h.ignored,
  nameOf: (id: string) => ({ name: `name ${id}` }),
  get: (id: string) => (h.known.has(id) ? { state: 'idle' } : undefined)
} }));
vi.mock('./host-links.svelte', () => ({ hostKeyOfRoute: () => 'local' }));
vi.mock('./show-terminal', () => ({ routeToTerminal: () => h.route }));
vi.mock('./unplaced.svelte', () => ({
  unplacedStore: { get hosts() { return h.hosts; }, changed: h.changed },
  unplacedLabel: (p: { processId: string }) => `label ${p.processId}`
}));

import { clearAsk, ignoredTerminals, ignoreTerminal } from './ask-clear';

const unplaced = (processId: string, attention?: unknown) => [{ key: 'me@box:22', label: 'box', uri: 'workspace://me@box:22', processes: [{ processId, sessionManagerId: 'theirs', attention }] }];

beforeEach(() => {
  h.sent.length = 0;
  h.answer = { ok: true };
  h.hosts = [];
  h.route = undefined;
  h.managers.clear();
  h.holds.clear();
  h.ignored = [];
  h.known.clear();
  h.changed.mockClear();
});

describe('clearing and ignoring a terminal\'s ask', () => {
  it('goes to the host an unplaced terminal is on, never by its own unknown session (which would reach this computer)', async () => {
    h.hosts = unplaced('p1');
    h.route = 'host:me@box:22';
    h.managers.set('p1', 'theirs');
    expect(await clearAsk('p1', 7)).toBeNull();
    expect(h.sent).toEqual([['process:set-attention', { sessionManagerId: 'host:me@box:22', processId: 'p1', clear: 7 }]]);
    expect(h.changed).toHaveBeenCalledOnce();
  });

  it('sends nothing, and says so, when its host cannot be reached', async () => {
    h.hosts = unplaced('p1');
    h.managers.set('p1', 'theirs');
    expect(await ignoreTerminal('p1', true)).toContain('not connected');
    expect(await ignoreTerminal('elsewhere', true)).toContain('not connected');
    expect(h.sent).toEqual([]);
  });

  it('goes to the session of a terminal on a desktop, and passes on a refusal', async () => {
    h.managers.set('p1', 'sm1');
    h.answer = { ok: false, error: { message: 'No such terminal.' } };
    expect(await ignoreTerminal('p1', true)).toBe('No such terminal.');
    expect(h.sent).toEqual([['process:set-attention', { sessionManagerId: 'sm1', processId: 'p1', ignored: true }]]);
  });

  it('says a daemon is too old when it refuses the call, and asks nothing when it named no ask', async () => {
    h.managers.set('p1', 'sm1');
    expect(await clearAsk('p1', null)).toContain('has not said yet which question');
    expect(h.sent).toEqual([]);
    h.answer = { ok: false, error: { message: 'x', payload: { code: 'unsupported' } } };
    expect(await clearAsk('p1', 7)).toContain('older version');
  });

  it('a wait only this window put there is cleared here', async () => {
    h.holds.add('p1');
    expect(await clearAsk('p1', null)).toBeNull();
    expect(h.sent).toEqual([]);
  });

  it("a wait of this window's hides the program's own ask, so clearing it leaves that ask to show", async () => {
    h.managers.set('p1', 'sm1');
    h.holds.add('p1');
    expect(await clearAsk('p1', 7)).toBeNull();
    expect(h.sent, 'nobody saw ask 7').toEqual([]);
    await clearAsk('p1', 7);
    expect(h.sent).toHaveLength(1);
  });

  it('lists the ignored, on a desktop or not; the push outranks an older listing', () => {
    h.hosts = [...unplaced('far', { ignored: true }), ...unplaced('undone', { ignored: true })];
    h.ignored = ['near'];
    h.known.add('undone');
    expect(ignoredTerminals().map((t) => [t.processId, t.title, t.hostKey])).toEqual([['far', 'label far', 'me@box:22'], ['near', 'name near', 'local']]);
  });
});
