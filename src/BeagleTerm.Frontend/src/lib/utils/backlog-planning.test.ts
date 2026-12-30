import { describe, expect, it } from 'vitest';
import { backlogDetail, backlogStateWord, displayOrder, moveTarget, parseBacklogHostState, parseBacklogItem, type BacklogItem } from './backlog';
import { parsePlanning, parseSharedFiles } from './backlog-planning';

const item = (id: string, over: Record<string, unknown> = {}): BacklogItem =>
  parseBacklogItem({ id, project: 'origin:x/app', projectName: 'app', agent: 'claude', prompt: 'p', title: id, priority: 'normal', rank: 1, state: 'entered', createdAt: '2026-12-08T10:00:00Z', ...over })!;

const PLAN = {
  summary: 'One line per request', touches: ['src/logging/'], touchesTotal: 3, reliesOn: [], reliesOnTotal: 0, changedSince: [], changedSinceTotal: 0,
  commit: 'abc', checkedAt: 5, testedBy: 'the logging tests', needs: { cores: 4, memMb: 8192, kind: null }, dependsOn: [], questions: ['Keep the old form?'], writtenBy: 'claude', writtenAt: 4
};

describe('an item and its plan, as the host sends them', () => {
  it('keeps the plan, how many paths were left out, and why the item is not ready', () => {
    const p = item('a', { planning: { revision: 2, now: false, why: { code: 'question', text: 'The plan has a question for you' }, plan: PLAN } }).planning!;
    expect(p).toMatchObject({ revision: 2, now: false, why: { code: 'question', itemId: null, text: 'The plan has a question for you' } });
    expect(p.plan).toMatchObject({ touches: ['src/logging/'], touchesTotal: 3, needs: { cores: 4, memMb: 8192, kind: null }, questions: ['Keep the old form?'] });
  });

  it('asks while its host says so; one from before asks until the answer waits for a plan', () => {
    const asks = (over: object) => parsePlanning({ why: { code: 'question', text: 'x' }, plan: PLAN, ...over })!.asks;
    expect([asks({ asks: true }), asks({ asks: false }), asks({}), asks({ waits: true }), asks({ why: { code: 'held', text: 'x' } })]).toEqual([true, false, true, false, false]);
  });

  it('says what is refactored first, or that nothing is; a plan of an older host says neither', () => {
    const first = (refactorFirst?: unknown) => parsePlanning({ plan: { ...PLAN, size: 'l', refactorFirst } })!.plan!.refactorFirst;
    expect(first({ what: 'One reader', serves: ['a', 'b'] })).toEqual({ what: 'One reader', serves: ['a', 'b'] });
    expect(first({ what: 'The code is ready for it' })).toEqual({ what: 'The code is ready for it', serves: [] });
    expect(first()).toBeNull();
    expect(first({ serves: ['a'] })).toBeNull();
  });

  it('says that the work changes nothing only when its plan does, not for an empty list', () => {
    const nothing = (over: object) => parsePlanning({ plan: { ...PLAN, touches: [], ...over } })!.plan!.changesNothing;
    expect(nothing({ changesNothing: true })).toBe(true);
    expect(nothing({})).toBe(false);
  });

  it('an item holds nobody\'s files only when its host says so; an older one does not', () => {
    expect(parsePlanning({ changesNoFile: true })!.changesNoFile).toBe(true);
    expect(parsePlanning({ plan: { ...PLAN, touches: [], changesNothing: true } })!.changesNoFile).toBe(false);
  });

  it('a host that starts items without a plan sends none, and neither does an older one', () => {
    expect(item('a', { state: 'queued', planning: null }).planning).toBeNull();
    expect(item('a', { state: 'queued' }).planning).toBeNull();
    expect(parsePlanning('ready')).toBeNull();
  });

  it('what is missing or of another kind becomes unknown, never a made-up value', () => {
    const p = parsePlanning({ plan: { touches: 'all', checkedAt: 'now', needs: {} }, used: { tries: 1 }, answers: [{ answer: 'yes' }], why: { text: 'no code' } })!;
    expect(p).toMatchObject({ revision: 0, why: null, answers: [], used: { tries: 1, seconds: 0, listCostUsd: null } });
    expect(p.plan).toMatchObject({ touches: [], touchesTotal: 0, checkedAt: null, commit: null, needs: { cores: null, memMb: null, kind: null } });
  });

  it('the user may finish what its host says so of; an older host says it only of an agent that has ended', () => {
    expect(parsePlanning({ landing: null, maySettle: true })!.maySettle).toBe(true);
    expect(parsePlanning({ landing: 'waiting' })!.maySettle).toBe(true);
    expect(parsePlanning({ landing: null })!.maySettle).toBe(false);
    expect(parsePlanning({ landing: 'landed', maySettle: false })!.maySettle).toBe(false);
  });

  it('the host says what it does about plans; a push without it leaves that as it was, and null takes it away', () => {
    const first = parseBacklogHostState({ plans: { onItsOwn: true, writer: true, accountShort: false, usedItems: 2 } });
    expect(first.plans).toEqual({ onItsOwn: true, writer: true, accountShort: false, tellsWhenPlanned: false, used: null, usedItems: 2 });
    expect(parseBacklogHostState({ running: 1 }, first).plans).toEqual(first.plans);
    expect(parseBacklogHostState({ plans: null }, first).plans).toBeUndefined();
  });

  it('names the shared files only where a project was asked for', () => {
    expect(parseSharedFiles({ onItsOwn: true })).toBeNull();
    expect(parseSharedFiles({ shared: [{ path: 'go.sum', merge: 'run go mod tidy' }, { merge: 'x' }] })).toEqual([{ path: 'go.sum', merge: 'run go mod tidy' }]);
  });
});

describe('entered and ready items beside the others', () => {
  it('lists what may start before what may not', () => {
    const all = [item('done', { state: 'finished' }), item('new'), item('ready', { state: 'ready' }), item('live', { state: 'running' })];
    expect(displayOrder(all).map((i) => i.id)).toEqual(['live', 'ready', 'new', 'done']);
  });

  it('an item moves among those of its own state', () => {
    const all = [item('r1', { state: 'ready', rank: 1 }), item('e1', { rank: 2 }), item('r2', { state: 'ready', rank: 3 }), item('e2', { rank: 4 })];
    expect(moveTarget(all, 'r2', 'up')).toEqual({ beforeId: 'r1' });
    expect(moveTarget(all, 'e1', 'down')).toEqual({ position: 'bottom' });
    expect(moveTarget([item('live', { state: 'running' })], 'live', 'up')).toBeNull();
  });

  it('says the state, and why an entered one is not ready', () => {
    expect(backlogStateWord({ state: 'ready', activity: null })).toBe('ready to run');
    expect(backlogDetail(item('a', { planning: { why: { code: 'no-plan', text: 'No plan yet' } } }))).toBe('No plan yet');
  });
});
