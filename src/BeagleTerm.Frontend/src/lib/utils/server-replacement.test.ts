import { describe, it, expect } from 'vitest';
import {
  headerReplaceModel, hostWords, isInFlight, needsChoice, onOlderServerAgain, onReplaceReply, onReplaceStarted, onReplaceState,
  onReplaceTimeout, parseReplacePreview, plannedReplaces, replaceChoiceWords, replaceNowLabel, startReplace, type ReplaceItem
} from './server-replacement';

const item = (key: string, over: Partial<ReplaceItem> = {}) => ({ ...startReplace(key, 0), label: key, ...over });

describe('a replace, as its host reports it', () => {
  it('lands only after the host was seen down: the old connection is still connected until then', () => {
    let i = startReplace('k', 0);
    i = onReplaceState(i, 'connected');
    expect(i.phase).toBe('sent');
    i = onReplaceState(i, 'reconnecting');
    expect(i).toMatchObject({ phase: 'running', seenDown: true });
    i = onReplaceState(i, 'connected');
    expect(i.phase).toBe('done');
  });

  it('fails on a failed reconnect, an older server again, a refused request or no answer', () => {
    expect(onReplaceState(startReplace('k', 0), 'failed', 'auth').error).toBe('auth');
    expect(onOlderServerAgain(startReplace('k', 0), 'no room to stage')!.phase).toBe('failed');
    expect(onOlderServerAgain({ ...startReplace('k', 0), phase: 'done' }, null)!.error).toBe('It kept its older server.');
    expect(onReplaceReply(startReplace('k', 0), { ok: false, error: 'timeout' })?.phase).toBe('failed');
    expect(onReplaceTimeout(startReplace('k', 0)).phase).toBe('failed');
  });

  it('drops a replace the backend says had nothing to replace', () => {
    expect(onReplaceReply(startReplace('k', 0), { ok: true, started: false })).toBeNull();
    const started = startReplace('k', 0);
    expect(onReplaceReply(started, { ok: true, started: true })).toBe(started);
  });

  it('a settled item ignores later states', () => {
    const done: ReplaceItem = { ...startReplace('k', 0), phase: 'done' };
    expect(onReplaceState(done, 'failed')).toBe(done);
    expect(onReplaceTimeout(done)).toBe(done);
  });
});

describe('the header line', () => {
  const older = (...keys: string[]) => keys.map((key) => ({ key, label: key }));

  it('is absent when nothing is older, replacing or failed', () => {
    expect(headerReplaceModel([], [])).toBeNull();
    expect(headerReplaceModel([], [item('a', { phase: 'done' })])).toBeNull();
  });

  it('offers "Replace server" for one host and "Replace all (N)" for several, explaining the restart', () => {
    const one = headerReplaceModel(older('buildhost2'), [])!;
    expect(one.primary).toMatchObject({ kind: 'offer', label: 'Replace server', keys: ['buildhost2'] });
    expect(one.primary.title).toContain('Brings the session server on buildhost2');
    const many = headerReplaceModel(older('a', 'b', 'c'), [])!;
    expect(many.primary).toMatchObject({ label: 'Replace all (3)', keys: ['a', 'b', 'c'] });
    expect(many.primary.title).toMatch(/^a, b and c are running an older session server/);
  });

  it('shows progress while replaces run, counting settled ones', () => {
    const m = headerReplaceModel([], [
      item('a', { phase: 'done' }), item('b', { phase: 'running' }), item('c'),
      item('d', { phase: 'failed', error: 'x' }), item('e', { phase: 'running' })
    ])!;
    expect(m.primary).toMatchObject({ kind: 'progress', label: 'Replacing 2/5…', keys: [] });
    expect(m.progress).toEqual({ settled: 2, total: 5 });
    expect(m.failed).toEqual([{ key: 'd', label: 'd', error: 'x' }]);
    expect(headerReplaceModel([], [item('a')])!.primary.label).toBe('Replacing server…');
  });

  it('keeps failures visible with a retry once nothing else is left', () => {
    const m = headerReplaceModel(older('a'), [item('a', { phase: 'failed', error: 'kept' })])!;
    // A host that failed and came back older is listed as the failure, not offered twice.
    expect(m.offer).toEqual([]);
    expect(m.primary).toMatchObject({ kind: 'retry', label: 'Retry replace', keys: ['a'] });
  });

  it('offers what is still older beside a failure', () => {
    const m = headerReplaceModel(older('a', 'b'), [item('a', { phase: 'failed' })])!;
    expect(m.primary).toMatchObject({ kind: 'offer', keys: ['b'] });
    expect(m.failed.map((f) => f.key)).toEqual(['a']);
  });
});

describe('replace when idle', () => {
  it('waits with no answer cap, starts on the go-ahead, and a cancel offers the host again', () => {
    const w = startReplace('hub', 0, 'idle');
    expect(w.phase).toBe('waiting');
    expect(isInFlight(w)).toBe(false);
    expect(onReplaceTimeout(w)).toBe(w);
    // Connection states do not move a waiting replace: only the daemon's go-ahead does.
    expect(onReplaceState(w, 'reconnecting')).toBe(w);
    expect(onReplaceStarted(w, 5)).toMatchObject({ phase: 'sent', startedAt: 5 });
    expect(onOlderServerAgain(w)).toBeNull();
  });

  it('shows a waiting host in the header with Keep older server, not as an offer', () => {
    const m = headerReplaceModel([{ key: 'hub', label: 'hub' }], [item('hub', { phase: 'waiting' })])!;
    expect(m.offer).toEqual([]);
    expect(m.waiting).toEqual([{ key: 'hub', label: 'hub' }]);
    expect(m.primary).toMatchObject({ kind: 'keep', label: 'Keep older server', keys: ['hub'] });
  });
});

describe('what a replace would stop', () => {
  const wire = {
    total: 4, working: 2, needsInput: 1, idle: 1,
    terminals: [
      { processId: 'p1', name: 'claude', state: 'working', cwd: '~/work/core/agnt' },
      { processId: 'p2', name: 'claude', state: 'working', cwd: '~/work/core/bt' },
      { processId: 'p3', name: 'codex', state: 'needs-input', cwd: '~/work/x' },
      { processId: 'p4', name: 'bash', state: 'idle' }
    ]
  };

  it('words each host from the daemon: counts, then each terminal by name and place', () => {
    const preview = parseReplacePreview(wire)!;
    const words = hostWords({ key: 'hub', label: 'hub', preview });
    expect(words.summary).toBe('4 terminals — 2 working, 1 waiting for you');
    expect(words.lines[0]).toBe('claude in ~/work/core/agnt — working');
    expect(words.lines[2]).toBe('codex in ~/work/x — waiting for you');
    expect(words.lines[3]).toBe('bash — idle');
    expect(hostWords({ key: 'hub', label: 'hub', preview }, 2).more).toBe(2);
    expect(hostWords({ key: 'e', label: 'e', preview: parseReplacePreview({ total: 0, terminals: [] }) }).summary)
      .toBe('Nothing running — replaced right away');
    expect(hostWords({ key: 'x', label: 'x', preview: null, error: 'timed out' }).summary).toBe('timed out');
    expect(parseReplacePreview({ nope: 1 })).toBeNull();
  });

  it('asks only when something runs somewhere, and never assumes an unreachable host is empty', () => {
    const empty = { key: 'a', label: 'a', preview: parseReplacePreview({ total: 0 }) };
    const busy = { key: 'b', label: 'b', preview: parseReplacePreview(wire) };
    expect(needsChoice([empty])).toBe(false);
    expect(needsChoice([empty, busy])).toBe(true);
    expect(needsChoice([{ key: 'c', label: 'c', preview: null }])).toBe(true);
  });

  it('says how many terminals Replace now stops across every host', () => {
    const empty = { key: 'a', label: 'a', preview: parseReplacePreview({ total: 0 }) };
    const busy = { key: 'b', label: 'b', preview: parseReplacePreview(wire) };
    const one = { key: 'c', label: 'c', preview: parseReplacePreview({ total: 1, idle: 1 }) };
    expect(replaceNowLabel([empty, busy, one])).toBe('Replace now — stops 5 terminals');
    expect(replaceNowLabel([one])).toBe('Replace now — stops 1 terminal');
    expect(replaceNowLabel([busy, { key: 'x', label: 'x', preview: null }])).toBe('Replace now — stops 4 terminals or more');
  });

  it('applies the one choice per host: when idle on a host with nothing running is a replace now', () => {
    const empty = { key: 'a', label: 'a', preview: parseReplacePreview({ total: 0 }) };
    const busy = { key: 'b', label: 'b', preview: parseReplacePreview(wire) };
    const unknown = { key: 'c', label: 'c', preview: null };
    expect(plannedReplaces([empty, busy, unknown], 'idle')).toEqual([
      { key: 'a', when: 'now' }, { key: 'b', when: 'idle' }, { key: 'c', when: 'idle' }
    ]);
    expect(plannedReplaces([empty, busy], 'now').map((p) => p.when)).toEqual(['now', 'now']);
  });
});

describe('a replace the daemon will do as a live upgrade', () => {
  // The daemon's answer to server.shutdownPreview {liveUpgrade: true}: `total` and `terminals` are what is CUT OFF.
  const live = {
    liveUpgrade: true, moving: 6, total: 1, working: 1, needsInput: 0, idle: 0, commands: 0, chats: 1, shells: 2,
    terminals: [{ processId: 'p9', name: 'claude', state: 'working', cwd: '~/work/x' }]
  };
  const host = (key: string, wire: unknown) => ({ key, label: key, preview: parseReplacePreview(wire) });

  it('is worded as an upgrade, terminals kept running, never as a stop', () => {
    const hosts = [host('hub', live)];
    expect(replaceNowLabel(hosts)).toBe('Upgrade now — terminals keep running');
    const words = replaceChoiceWords(hosts);
    expect(words.title).toBe('Upgrade the session server on hub?');
    expect(words.waitLabel).toBe('Upgrade when idle');
    expect(words.lead).toContain('terminals keep running');
    expect(words.lead).not.toContain('stops every terminal');
  });

  it('lists only what the daemon says is cut off', () => {
    const words = hostWords(host('hub', live));
    expect(words.summary).toBe('6 terminals keep running; 1 terminal that cannot move restarts, 1 agent chat restarts, 2 PowerShell tabs restart their session (1 working)');
    expect(words.lines).toEqual(['claude in ~/work/x — working']);
    expect(hostWords(host('hub', { liveUpgrade: true, moving: 3, total: 0, terminals: [] })).summary)
      .toBe('3 terminals keep running; nothing stops');
    expect(hostWords(host('hub', { liveUpgrade: true, moving: 1, total: 0, commands: 1, terminals: [] })).summary)
      .toBe('1 terminal keeps running; 1 running PowerShell command stops');
  });

  it('needs no choice, and does not wait, when nothing would be cut off', () => {
    const quiet = host('hub', { liveUpgrade: true, moving: 6, total: 0, terminals: [] });
    expect(needsChoice([quiet])).toBe(false);
    expect(plannedReplaces([quiet], 'idle')).toEqual([{ key: 'hub', when: 'now' }]);
    const command = host('hub', { liveUpgrade: true, moving: 6, total: 0, commands: 1, terminals: [] });
    expect(needsChoice([command])).toBe(true);
    expect(plannedReplaces([command], 'idle')).toEqual([{ key: 'hub', when: 'idle' }]);
  });

  it('keeps the full stop wording when any host cannot upgrade live, and says why', () => {
    const cannot = host('win', {
      liveUpgrade: false, liveUpgradeUnavailable: 'a terminal was started outside the PTY host', total: 2, working: 1,
      terminals: []
    });
    const hosts = [host('hub', live), cannot];
    expect(replaceNowLabel(hosts)).toBe('Replace now — stops 3 terminals');
    const words = replaceChoiceWords(hosts);
    expect(words.title).toBe('Replace the session servers on 2 hosts?');
    expect(words.lead).toContain('stops every terminal');
    expect(words.lead).toContain('It cannot be upgraded live: a terminal was started outside the PTY host.');
    expect(words.waitLabel).toBe('Drain, then replace');
  });

  it('reads a daemon that predates the question as the full stop', () => {
    const old = host('hub', { total: 2, working: 0, terminals: [] });
    expect(old.preview!.live).toBe(false);
    expect(replaceNowLabel([old])).toBe('Replace now — stops 2 terminals');
    expect(replaceChoiceWords([old]).title).toBe('Replace the session server on hub?');
  });
});
