/**
 * The Inbox follows what happened at an agent's terminal, not only clicks on its rows. The daemon decides
 * (InboxRule) and broadcasts through the stores' own frames; these tests hold the page to its half: it
 * sends facts (process-look.svelte.ts), never verdicts, and it applies the daemon's verdicts the same way
 * in every window.
 */
import { describe, it, expect, beforeEach, vi } from 'vitest';

const mockTryRequest = vi.hoisted(() => vi.fn());
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => mockTryRequest(...a) }));

const attention = vi.hoisted(() => ({ request: vi.fn(), clear: vi.fn() }));
vi.mock('./attention.svelte', () => ({ attentionStore: attention }));

const located = vi.hoisted(() => new Map<string, { desktopId: string; desktopName?: string }>());
vi.mock('./desktop.svelte', () => ({
  desktopStore: {
    locateDaemonProcess: (id: string) => located.get(id),
    locateDaemonProcessPane: () => undefined,
    desktops: []
  }
}));

import { notices, createNoticesStore } from './notices.svelte';
import { createLookReporter, LOOK_HEARTBEAT_MS, MAX_LOOK_PROCESSES, type LookPayload } from './process-look.svelte';
import { createProcessAttention } from './process-attention';
import type { ProcessActivityListener } from './process-activity.svelte';
import type { TurnOutcome } from './turn-outcomes.svelte';
import { noticeStateWord } from '$lib/utils/notice-acts';

const wire = (id: string, extra: Record<string, unknown> = {}) => ({
  id,
  projectKey: 'origin:github.com/acme/app',
  projectName: 'app',
  kind: 'update',
  severity: 'info',
  title: `title ${id}`,
  actions: [],
  from: { processId: 'p-agent', name: 'claude · app', agent: 'claude' },
  createdAt: '2026-12-01T09:00:00Z',
  updatedAt: '2026-12-01T09:00:00Z',
  readAt: null,
  resolved: null,
  ...extra
});

async function listed(store: typeof notices, sm: string, list: unknown[]) {
  mockTryRequest.mockResolvedValueOnce({ ok: true, value: { notices: list } });
  await store.refresh(sm, null);
}

describe('the Inbox follows the daemon\'s verdicts on notices', () => {
  beforeEach(() => {
    notices.reset();
    mockTryRequest.mockReset();
    attention.request.mockReset();
    attention.clear.mockReset();
    located.clear();
  });

  it('a typed answer resolves an action notice: it leaves Needs you, its light goes out, and it says handled', async () => {
    located.set('p-agent', { desktopId: 'd1', desktopName: 'Work' });
    await listed(notices, 'sm1', [wire('a', { kind: 'action', title: 'Approve the deploy?' })]);
    expect(notices.unread.map((n) => n.id)).toEqual(['a']);
    expect(attention.request).toHaveBeenCalledWith('d1', 'notice:a', 'Approve the deploy?', expect.anything());

    // The user answered in the agent's terminal; the daemon resolved it and broadcast the change.
    notices.changed({ sessionId: 'sm1', notice: wire('a', {
      kind: 'action', readAt: '2026-12-01T09:01:00Z', resolved: { reason: 'answered', at: '2026-12-01T09:01:00Z' }
    }) });

    expect(notices.unread).toEqual([]);
    expect(attention.clear).toHaveBeenCalledWith('d1', 'notice:a');
    const n = notices.find('local', 'a')!;
    expect(n.resolved).toEqual({ reason: 'answered', at: '2026-12-01T09:01:00Z' });
    expect(noticeStateWord(n)).toBe('handled');
  });

  it('a look marks an update read, which is seen, not handled', async () => {
    await listed(notices, 'sm1', [wire('u')]);
    notices.changed({ sessionId: 'sm1', notice: wire('u', { readAt: '2026-12-01T09:02:00Z' }) });
    expect(notices.unread).toEqual([]);
    expect(noticeStateWord(notices.find('local', 'u')!)).toBe('read');
  });

  it('a re-post with the same key brings it back unread and unresolved; a withdrawal says it went', async () => {
    await listed(notices, 'sm1', [wire('k', { key: 'build', readAt: '2026-12-01T09:02:00Z', resolved: { reason: 'answered', at: 'x' } })]);
    expect(notices.unread).toEqual([]);

    notices.changed({ sessionId: 'sm1', notice: wire('k', { key: 'build', title: 'Build failed again', updatedAt: '2026-12-01T09:10:00Z' }) });
    expect(notices.unread.map((n) => n.title)).toEqual(['Build failed again']);
    expect(noticeStateWord(notices.find('local', 'k')!)).toBeNull();

    notices.removed({ sessionId: 'sm1', ids: ['k'], reason: 'withdrawn' });
    expect(notices.unread).toEqual([]);
    expect(notices.gone('local', 'k')?.reason).toBe('withdrawn');
  });

  it('a second window applies the same frame the same way', async () => {
    const other = createNoticesStore();
    await listed(notices, 'sm1', [wire('a', { kind: 'action' }), wire('b')]);
    await listed(other, 'sm1', [wire('a', { kind: 'action' }), wire('b')]);

    const frames = [
      { sessionId: 'sm1', notice: wire('a', { kind: 'action', readAt: 't', resolved: { reason: 'answered', at: 't' } }) },
      { sessionId: 'sm1', notice: wire('b', { readAt: 't' }) }
    ];
    for (const f of frames) { notices.changed(f); other.changed(f); }

    expect(other.unread).toEqual(notices.unread);
    expect(other.unread).toEqual([]);
    expect(noticeStateWord(other.find('local', 'a')!)).toBe('handled');
    expect(noticeStateWord(other.find('local', 'b')!)).toBe('read');
    other.reset();
  });

  it('a look is only a fact: reporting one changes nothing in the page, an action notice included', async () => {
    await listed(notices, 'sm1', [wire('a', { kind: 'action' }), wire('u')]);
    mockTryRequest.mockClear();
    const sent: LookPayload[] = [];
    const reporter = createLookReporter({ viewer: 'v1', send: (_sm, p) => sent.push(p), setInterval: () => 1, clearInterval: () => {} });
    reporter.set([{ processId: 'p-agent', sessionManagerId: 'sm1' }]);
    reporter.beat();
    expect(sent).toHaveLength(2);
    expect(notices.unread.map((n) => n.id).sort()).toEqual(['a', 'u']);
    // Nothing was marked read from here: no notice:read went out.
    expect(mockTryRequest).not.toHaveBeenCalled();
  });
});

describe('the look reporter', () => {
  const make = () => {
    const sent: Array<{ sm: string; p: LookPayload }> = [];
    let tick: (() => void) | null = null;
    const cleared = vi.fn();
    const reporter = createLookReporter({
      viewer: 'page-1',
      send: (sm, p) => sent.push({ sm, p }),
      setInterval: (fn, ms) => { expect(ms).toBe(LOOK_HEARTBEAT_MS); tick = fn; return 7; },
      clearInterval: cleared
    });
    return { reporter, sent, beat: () => tick?.(), cleared };
  };

  it('reports a host only when what it shows there changes, and ends a host it no longer shows', () => {
    const { reporter, sent } = make();
    reporter.set([{ processId: 'p1', sessionManagerId: 'local' }]);
    reporter.set([{ processId: 'p1', sessionManagerId: 'local' }]);
    expect(sent.map((s) => [s.sm, s.p.processIds])).toEqual([['local', ['p1']]]);

    reporter.set([{ processId: 'w1', sessionManagerId: 'wsl' }]);
    expect(sent.slice(1).map((s) => [s.sm, s.p.processIds])).toEqual([['wsl', ['w1']], ['local', []]]);
  });

  it('numbers its reports so two that cross cannot leave a stale look, and names the page', () => {
    const { reporter, sent } = make();
    reporter.set([{ processId: 'p1', sessionManagerId: 'local' }]);
    reporter.set([]);
    reporter.set([{ processId: 'p2', sessionManagerId: 'local' }]);
    expect(sent.map((s) => s.p.seq)).toEqual([1, 2, 3]);
    expect(new Set(sent.map((s) => s.p.viewer))).toEqual(new Set(['page-1']));
  });

  it('repeats a look that lasts (the daemon\'s lease) and stops repeating when nothing is looked at', () => {
    const { reporter, sent, beat, cleared } = make();
    reporter.set([{ processId: 'p1', sessionManagerId: 'local' }]);
    beat();
    beat();
    expect(sent.map((s) => s.p.processIds)).toEqual([['p1'], ['p1'], ['p1']]);
    reporter.stop();
    expect(sent.at(-1)!.p.processIds).toEqual([]);
    expect(cleared).toHaveBeenCalledWith(7);
  });

  it('names at most the daemon\'s bound of terminals per host', () => {
    const { reporter, sent } = make();
    reporter.set(Array.from({ length: MAX_LOOK_PROCESSES + 3 }, (_, i) => ({ processId: `p${i}`, sessionManagerId: 'local' })));
    expect(sent[0].p.processIds).toHaveLength(MAX_LOOK_PROCESSES);
  });
});

describe('an agent\'s question, answered in its terminal', () => {
  it('is filed as asked by the daemon\'s word, and leaves when the daemon stops reporting it', () => {
    let listener: ProcessActivityListener = {};
    const filed: TurnOutcome[] = [];
    const retract = vi.fn();
    const settle = vi.fn();
    createProcessAttention({
      locate: () => ({ desktopId: 'd1', label: 'claude' }),
      request: vi.fn(),
      clear: vi.fn(),
      subscribe: (l) => { listener = l; return () => {}; },
      outcomes: { file: (o) => filed.push(o), retract, settle }
    }).start();

    listener.activity?.('dp-1', { state: 'idle', outcome: { at: 1, said: 'Push it now', kind: 'asked' } });
    expect(filed[0]).toMatchObject({ daemonProcessId: 'dp-1', kind: 'asked' });
    // The user typed the answer; the daemon resolved the turn (InboxRule) and its next report has none.
    listener.activity?.('dp-1', { state: 'working' });
    expect(retract).toHaveBeenCalledWith('dp-1');
    expect(settle).not.toHaveBeenCalled();
  });
});
