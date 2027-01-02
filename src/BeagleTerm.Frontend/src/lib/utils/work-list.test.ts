import { beforeEach, describe, expect, it } from 'vitest';
import { parseBacklogHostState, parseBacklogItem, type BacklogItem } from './backlog';
import { resolveFormats, useFormats } from './formats.svelte';
import { countWords, dropTarget, hostWords, partOf, rowActs, rowNote, rowWhen, usageWords, workParts, type WorkHost, type WorkRow } from './work-list';
import type { PlanLine } from './project-plan';
import type { PlannedItem } from '$lib/types/project-plan';

const NOW = Date.UTC(2026, 11, 8, 12);
const HOUR = 3_600_000;
const APP = 'origin:github.com/acme/app';
const PLAN = { summary: 's', touches: ['src/'], commit: 'abc', checkedAt: NOW, needs: { cores: 1, memMb: 512 }, questions: [] as string[] };

const item = (id: string, over: Record<string, unknown> = {}): BacklogItem => parseBacklogItem({
  id, project: APP, projectName: 'app', agent: 'claude', prompt: 'p', title: id, priority: 'normal', rank: 1, state: 'ready', createdAt: '2026-12-08T10:00:00Z', ...over
})!;
const host = (hostKey: string, items: BacklogItem[], over: Record<string, unknown> = {}): WorkHost =>
  ({ ...parseBacklogHostState({ maxRunning: 3, running: 2, paused: { global: false, projects: [] }, ...over }), hostKey, items: Object.fromEntries(items.map((i) => [i.id, i])) } as WorkHost);
const planned = (id: string, over: Partial<PlannedItem> = {}): PlannedItem => ({
  id, project: APP, projectName: 'app', title: id, agent: 'claude', priority: 'normal', state: 'ready', startedAt: null, place: 1,
  starts: { halfBy: NOW + HOUR, mostBy: NOW + 2 * HOUR }, ends: { halfBy: NOW + 2 * HOUR, mostBy: NOW + 3 * HOUR }, unknown: null, effect: null, was: null, ...over
} as PlannedItem);
const line = (hostKey: string, items: PlannedItem[]) => ({ hostKey, hostLabel: hostKey, plan: { items } }) as unknown as PlanLine;
const row = (i: BacklogItem, p: PlannedItem | null = null): WorkRow => ({ key: `local ${i.id}`, hostKey: 'local', hostLabel: 'This PC', item: i, planned: p });
const label = (h: string) => h;
const all = { start: true, manage: true };
const entered = (code: string, text: string, planning: Record<string, unknown> = {}) => item('e', { state: 'entered', planning: { revision: 1, why: { code, text }, ...planning } });

beforeEach(() => {
  useFormats({ locale: 'en-GB', timeZone: 'UTC', hourCycle: 'h23', firstDay: 1 });
  return () => useFormats(resolveFormats());
});

describe('the parts', () => {
  it('follow the plan\'s order where there is one, and the queue\'s own where there is none', () => {
    const items = [item('a', { rank: 1 }), item('b', { rank: 2 }), item('late', { rank: 3 })];
    const p = workParts([host('local', items)], [line('local', [planned('b', { place: 1 }), planned('a', { place: 2 })])], label);
    expect(p.ready.map((r) => r.item.id)).toEqual(['b', 'a', 'late']);
    expect(workParts([host('local', items)], [], label).ready.map((r) => r.item.id)).toEqual(['a', 'b', 'late']);
  });

  it('put a starting item with what runs, and the last one ended first', () => {
    const p = workParts([host('local', [
      item('s', { state: 'starting' }), item('old', { state: 'failed', endedAt: '2026-12-08T09:00:00Z' }), item('new', { state: 'failed', endedAt: '2026-12-08T11:00:00Z' })
    ])], [], label);
    expect(p.running.map((r) => r.item.id)).toEqual(['s']);
    expect(p.failed.map((r) => r.item.id)).toEqual(['new', 'old']);
  });

  it('show what the plan names of a host that has not listed its items yet, and keep to one project where asked', () => {
    const other = item('x', { project: 'origin:github.com/acme/web' });
    const p = workParts([host('local', [item('a'), other])], [line('far', [planned('f')])], label, APP);
    expect(p.ready.map((r) => r.key)).toEqual(['local a', 'far f']);
    expect(countWords(p)).toBe('2 ready to run');
  });
});

describe('what a row says', () => {
  it('of a ready one: who runs it, what it needs, and when its plan was last held against main', () => {
    expect(rowNote(row(item('a', { planning: { revision: 1, plan: PLAN } })), NOW, false)).toEqual({ text: 'Claude, 1 core, 1 GB. Plan fits main as of 12:00', tone: 'quiet' });
    expect(rowNote(row(item('a', { planning: { revision: 1, plan: { ...PLAN, needs: { cores: 2.333, memMb: null } } } })), NOW, false).text).toContain('Claude, 2.3 cores.');
    expect(rowNote(row(item('a', { planning: { revision: 1, plan: { ...PLAN, commit: null, needs: null } } })), NOW, true).text).toBe('Claude on this PC. Plan last checked: 12:00');
    const before = { ...PLAN, checkedAt: NOW - 48 * HOUR };
    expect(rowNote(row(item('a', { planning: { revision: 1, plan: before } })), NOW, false).text).toMatch(/Plan fits main as of .*(Sun|6).*12:00$/);
  });

  it.each([
    ['its question, first', entered('question', 'x', { plan: { ...PLAN, questions: ['Keep it?', 'Where?'] } }), 'Question for you: Keep it? And 1 more.', 'need'],
    ['the reason, in the daemon\'s words', entered('overlaps', 'Changes src/ as "b" does'), 'Changes src/ as "b" does', 'quiet'],
    ['that it is being planned, and for how long', entered('no-plan', 'x', { now: true, since: NOW - 4 * 60_000 }), 'An agent is writing its plan, 4 min so far', 'quiet'],
    ['why the last try gave none', entered('no-plan', 'x', { problem: 'The agent stopped' }), 'No plan yet. The last try gave none: The agent stopped', 'trouble']
  ])('of an entered one: %s', (_n, i, text, tone) => {
    expect(rowNote(row(i), NOW, false)).toEqual({ text, tone });
  });

  it('of one behind an item that was put back: that, whatever else the row says', () => {
    const behind = { waitsBehind: 'You put back “X”, which it waits behind, so its turn may never come' };
    const say = (code: string, text: string, planning: Record<string, unknown>) => rowNote(row(entered(code, text, { ...behind, ...planning })), NOW, false).text;
    expect(say('waits-for', `Waits for it. ${behind.waitsBehind}`, {})).toBe(`Waits for it. ${behind.waitsBehind}`);
    expect(say('planned-again', 'x', { now: true })).toBe(`An agent is writing its plan. ${behind.waitsBehind}`);
    expect(say('question', 'x', { plan: { ...PLAN, questions: ['Keep it?'] } })).toBe(`Question for you: Keep it? ${behind.waitsBehind}`);
  });

  it('of one without a plan: what its host does about plans', () => {
    const say = (plans: Record<string, unknown>) => rowNote(row(entered('no-plan', 'x')), NOW, false, { onItsOwn: true, writer: true, accountShort: false, used: null, usedItems: 0, ...plans } as never).text;
    expect(say({})).toBe('No plan yet. An agent writes it when there is room');
    expect(say({ accountShort: true })).toContain('an AI account would run out');
    expect(say({ writer: false })).toContain('No agent on its computer can write one');
    expect(say({ onItsOwn: false })).toContain('only when you ask');
  });

  it('gives a time only where the plan has one', () => {
    expect(rowWhen(row(entered('no-plan', 'x')), NOW)).toBeNull();
    expect(rowWhen(row(item('a')), NOW)).toEqual({ main: 'When a place frees', basis: 'no basis for a time yet', tone: 'quiet' });
    expect(rowWhen(row(item('a'), planned('a')), NOW)).toMatchObject({ basis: 'expected start' });
  });

  it('says how full a host is, and what planning used', () => {
    expect(hostWords(host('local', [], { paused: { global: true, projects: [] } }))).toBe('2 of 3 agents running, paused, so nothing new starts');
    expect(hostWords(host('local', [], { limitSet: false, maxRunning: 16 }))).toBe('2 agents running');
    expect(usageWords({ tries: 2, seconds: 240, inputTokens: 100, cachedTokens: 0, outputTokens: 20, listCostUsd: 0.4 }, String, (n) => `$${n.toFixed(2)}`)).toBe('2 tries, 4 min, 120 tokens, about $0.40 at list prices');
    expect(usageWords({ tries: 1, seconds: 5, inputTokens: 0, cachedTokens: 0, outputTokens: 0, listCostUsd: null }, String, String)).toBe('1 try');
  });
});

describe('what a row offers', () => {
  const acts = (i: BacklogItem, may = all) => rowActs(row(i), may);
  it('only a ready item can be started, and only by who may start agents', () => {
    const r = item('a', { planning: { revision: 1, plan: PLAN } });
    expect(acts(r)).toEqual(['start']);
    expect(acts(r, { start: false, manage: false })).toEqual([]);
    expect(acts(item('a', { planning: { revision: 1, plan: PLAN, startAsked: true } }))).toEqual([]);
    expect(acts(item('q', { state: 'queued' }))).toEqual([]);
    for (const code of ['no-plan', 'question', 'overlaps', 'held', 'waits-for', 'code-changed']) expect(acts(entered(code, 'x', { plan: PLAN }))).not.toContain('start');
  });
  it.each([['question', ['answer']], ['held', ['go-on']], ['no-plan', ['plan']], ['keeps-changing', ['plan']], ['code-changed', []], ['overlaps', ['see-plan']], ['a-later-code', ['see-plan']]])('an entered item kept by %s', (code, want) => {
    expect(acts(entered(code, 'x', { plan: PLAN }))).toEqual(want);
  });
  it('an answered question is not asked again while its new plan is still to come', () => {
    const [said, plan] = ['You answered; it waits for a new plan', { ...PLAN, questions: ['Keep it?'] }];
    const waits = entered('question', said, { plan, answered: true, asks: false });
    expect(acts(waits)).toEqual(['see-plan']);
    expect(rowNote(row(waits), NOW, false)).toEqual({ text: said, tone: 'quiet' });
    const failed = entered('question', said, { plan, answered: true, asks: false, problem: 'The plan could not be written' });
    expect(acts(failed)).toEqual(['plan']);
    expect(rowNote(row(failed), NOW, false)).toEqual({ text: 'You answered. The last try at a new plan gave none: The plan could not be written', tone: 'trouble' });
  });

  it('one that has ended says that others wait for its files only when it changes any', () => {
    const ended = (changesNoFile: boolean) => rowNote(row(item('a', { state: 'finished', planning: { revision: 1, plan: PLAN, landing: 'waiting', changesNoFile } })), NOW, false).text;
    expect(ended(false)).toContain('Its work is not on main yet, so others wait for the same files');
    expect(ended(true)).toBe('Claude');
  });
  it('one that ended can be tried again from the window only', () => {
    const f = item('f', { state: 'failed' });
    expect(partOf(f)).toBe('failed');
    expect(acts(f)).toEqual(['retry']);
    expect(acts(f, { start: true, manage: false })).toEqual([]);
  });
  it('one whose agent can go on is reopened first, also from a device that starts agents', () => {
    const f = item('f', { state: 'finished', canReopen: true });
    expect(acts(f)).toEqual(['reopen', 'retry']);
    expect(acts(f, { start: true, manage: false })).toEqual(['reopen']);
    expect(acts(f, { start: false, manage: false })).toEqual([]);
  });
});

describe('a row dropped among the others', () => {
  const at = (id: string, priority: string, hostKey = 'local', over: object = {}) =>
    ({ key: `${hostKey} ${id}`, hostKey, hostLabel: hostKey, planned: null, item: { id, priority, state: 'entered', planning: {} }, ...over }) as unknown as WorkRow;
  const list = [at('h', 'high'), at('n1', 'normal'), at('n2', 'normal'), at('l', 'low')];
  const drop = (id: string, order: string, rows = list) => dropTarget(rows, `local ${id}`, order.split(' ').map((x) => (x.includes('/') ? x.replace('/', ' ') : `local ${x}`)));

  it.each([
    ['n2', 'h n2 n1 l', { beforeId: 'n1' }],
    ['n1', 'h n2 n1 l', { position: 'bottom' }],
    ['h', 'n1 n2 h l', { position: 'bottom', priority: 'normal' }],
    ['h', 'n1 h n2 l', { beforeId: 'n2' }],
    ['h', 'n1 n2 l h', { position: 'bottom', priority: 'low' }],
    ['l', 'h l n1 n2', { beforeId: 'n1' }],
    ['l', 'l h n1 n2', { beforeId: 'h' }],
    ['n1', 'n1 h n2 l', { beforeId: 'h' }]
  ])('%s to %s', (id, order, to) => { expect(drop(id, order)).toEqual(to); });

  it('counts the rows that are not shown yet', () => {
    expect(drop('h', 'n1 h')).toEqual({ beforeId: 'n2' });
  });
  it('goes by the rows of its own host', () => {
    const two = [at('a', 'normal'), at('x', 'normal', 'far'), at('b', 'normal')];
    expect(drop('a', 'far/x a b', two)).toBeNull();
    expect(drop('a', 'far/x b a', two)).toEqual({ position: 'bottom' });
  });
  it('does not move one whose line is not read: the move has an effect to show', () => {
    const ready = (id: string) => at(id, 'normal', 'local', { item: { id, priority: 'normal', state: 'ready', planning: {} } });
    expect(drop('a', 'b a', [ready('a'), ready('b')])).toBeNull();
  });
});
