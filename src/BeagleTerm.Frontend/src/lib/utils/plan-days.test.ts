import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { resolveFormats, useFormats } from './formats.svelte';
import {
  accountNote, accountWhen, assumptions, itemWhen, lineParts, machineWords, madeWords, moveByKey, moveChoices, moveEffect, pausedWords, placeChange, runNote, runsInOrder, runWhen
} from './plan-days';
import { backlogLines, mergeAccounts, mergeMachines } from './project-plan';
import { HOUR, MIN, NOW, planned, previewOf, run, scenes } from '$lib/components/plan/plan-fixtures';
import type { BacklogMove } from '$lib/types/project-plan';

beforeEach(() => useFormats({ locale: 'en-GB', timeZone: 'UTC', hourCycle: 'h23', firstDay: 1 }));
afterEach(() => useFormats(resolveFormats()));

const normal = () => scenes.normal().backlog[0].result!;
const busy = () => scenes.busyLine().backlog[0].result!;
const machinesOf = (name: 'normal' | 'busyLine') => mergeMachines(scenes[name]().machines);
const machineNamed = (name: string) => machinesOf('busyLine').find((m) => m.name === name)!;

describe('the line', () => {
  it('tells what runs, what is in line and what is paused apart', () => {
    const parts = lineParts(busy().items);
    expect(parts.running.map((i) => i.id)).toEqual(['b-passkeys']);
    expect(parts.queued.map((i) => i.id)).toEqual(['b-load', 'b-digest', 'b-guide', 'b-tiles', 'b-dutch', 'b-storms']);
    expect(parts.paused.map((i) => i.id)).toEqual(['b-relay']);
  });

  it('says what is paused', () => {
    expect(pausedWords(normal())).toBeNull();
    expect(pausedWords(busy())).toBe('Paused: paper-relay. Nothing more of it starts until it goes on.');
    expect(pausedWords({ ...normal(), paused: { global: true, projects: [] } })).toContain('nothing more starts');
    expect(pausedWords({ ...normal(), paused: { global: false, projects: ['gone'] } })).toBe('1 project is paused here.');
    // One with entered items only is not in the plan.
    expect(pausedWords({ ...normal(), paused: { global: false, projects: ['gone'] } }, [{ project: 'gone', projectName: 'tile-cache' }])).toBe('Paused: tile-cache. Nothing more of it starts until it goes on.');
    // Seen in a browser: pausing one project of a paused line changed nothing on screen.
    expect(pausedWords({ ...busy(), paused: { ...busy().paused, global: true } })).toBe('This line is paused: nothing more starts until it goes on. Also paused separately: paper-relay.');
  });
});

describe('where an item can go', () => {
  const of = (id: string, plan = busy()) => moveChoices(plan.items, plan.items.find((i) => i.id === id)!);
  const ids = (id: string) => of(id).map((c) => c.id);

  it('offers only what the daemon can do and what changes something', () => {
    expect(ids('b-load')).toEqual(['later', 'last', 'behind-others']);
    expect(ids('b-guide')).toEqual(['first-of-all', 'earlier', 'later', 'behind-others']);
    expect(ids('b-dutch')).toEqual(['first-of-all', 'first', 'earlier', 'behind-others']);
    expect(ids('b-storms')).toEqual(['first-of-all', 'first', 'earlier']);
    // It runs, or waits for its line to go on.
    expect(ids('b-passkeys')).toEqual([]);
    expect(ids('b-relay')).toEqual([]);
  });

  it('names an item of the same project as the place, and says when the priority changes', () => {
    expect(of('b-load').map((c) => c.move)).toEqual([
      { id: 'b-load', beforeId: 'b-dutch' }, { id: 'b-load', position: 'bottom', priority: 'normal' }, { id: 'b-load', position: 'top', priority: 'low' }]);
    expect(of('b-storms').map((c) => c.move)).toEqual([
      { id: 'b-storms', position: 'top', priority: 'urgent' }, { id: 'b-storms', beforeId: 'b-digest' }, { id: 'b-storms', beforeId: 'b-tiles' }]);
    // Before the next one it would get that one's low priority.
    expect(of('b-digest').find((c) => c.id === 'later')!.move).toEqual({ id: 'b-digest', position: 'bottom', priority: 'normal' });
    expect(of('b-dutch')[0].label).toBe('Ahead of all projects (makes it urgent)');
    expect(of('b-dutch')[2].label).toBe('Before "Getting started guide"');
  });

  it('has a key for a step and for the front', () => {
    const at = (id: string, key: string): BacklogMove | null => moveByKey(of(id), key);
    expect(at('b-guide', 'ArrowUp')).toEqual({ id: 'b-guide', beforeId: 'b-load' });
    expect(at('b-guide', 'ArrowDown')).toEqual({ id: 'b-guide', position: 'bottom', priority: 'normal' });
    expect(at('b-digest', 'ArrowUp')).toEqual({ id: 'b-digest', position: 'top', priority: 'urgent' });
    expect(at('b-dutch', 'Home')).toEqual({ id: 'b-dutch', beforeId: 'b-load' });
    expect(at('b-load', 'ArrowUp')).toBeNull();
    expect(at('b-load', 'x')).toBeNull();
  });
});

describe('what a move does', () => {
  const effect = (move: BacklogMove & { id: string }, plan = busy()) => moveEffect(previewOf(plan, move), plan, move.id, NOW)!;

  it('has the item first, then what gets later, then what gets earlier, each with its project', () => {
    const e = effect({ id: 'b-guide', beforeId: 'b-load' });
    expect(e).toMatchObject({ from: 3, to: 1, later: 2, earlier: 0, elsewhere: 0, priority: null });
    expect(e.rows.map((r) => [r.title, r.project, r.effect, r.moved])).toEqual([
      ['Getting started guide', 'orchard-api', 'earlier', true], ['Load test the new sign-in', 'orchard-api', 'later', false], ['Weekly digest e-mail', 'tidepool', 'later', false]]);
    expect(e.rows[1]).toMatchObject({ before: '18:20 to 20:20', after: '19:20 to tomorrow 00:20', change: '1 h to 4 h later' });
    expect(placeChange(e)).toBe('from 3 to 1 in line');
    expect(e.summary).toBe('Done 18:20 to 20:20, was to start not before 18:20. 2 later: 1 in orchard-api, 1 in tidepool.');
  });

  it('says the priority it gives, that nothing gets later, and what is not listed', () => {
    expect(effect({ id: 'b-digest', position: 'top', priority: 'urgent' }).summary)
      .toBe('Done 18:20 to 20:20, was 19:20 to tomorrow 00:20. Its priority becomes urgent. 1 later, in orchard-api.');
    const still = effect({ id: 'b-load', position: 'top' });
    expect([placeChange(still), still.summary]).toEqual(['stays 1 in line', 'Its own time stays the same. Nothing else gets later.']);
    const plan = { ...previewOf(normal(), { id: 'b-load', position: 'top' }), affectedElsewhere: 2 };
    expect(moveEffect(plan, normal(), 'b-load', NOW)!.summary).toBe('Its own time stays the same. 2 items that are not listed here change too.');
    expect(moveEffect(normal(), normal(), 'gone', NOW)).toBeNull();
  });

  it('says afterwards what was done', () => {
    expect(madeWords('Guide', { from: 3, to: 1, later: 2, earlier: 0 })).toBe('Guide is now 1 in line, it was 3. Others: 2 later.');
    expect(madeWords('Guide', { from: 1, to: 1, later: 0, earlier: 0 })).toBe('Guide is 1 in line. Nothing else changed.');
    expect(madeWords('Guide', null)).toBe('Guide was moved.');
  });

  it('puts the change where the time stands, and later stands out', () => {
    const plan = previewOf(normal(), { id: 'b-digest', beforeId: 'b-load' });
    expect(itemWhen(plan.items.find((i) => i.id === 'b-load')!, NOW)).toEqual({ main: '19:20 to tomorrow 00:20', basis: '1 h to 4 h later', tone: 'trouble' });
    expect(itemWhen(planned('a', 'A'), NOW)).toEqual({ main: '18:20 to 20:20', basis: null, tone: 'plain' });
  });
});

describe('a machine', () => {
  it('that is not read is said to be so, and is not idle', () => {
    expect(machineWords(machineNamed('garage'), NOW)).toMatchObject({ text: 'Does not answer, last seen 3 h ago', unread: 'It is not read now, so it is not counted as free.', idle: false });
    expect(machineWords({ ...machineNamed('loft'), asOf: NOW - 3 * HOUR }, NOW)).toMatchObject({ unread: 'This is an old reading, so it is not counted as free.', idle: false });
    expect(machineWords(machineNamed('loft'), NOW)).toMatchObject({ unread: null, idle: true });
  });

  it('says when it is away, and that a computer on its own lists no runs', () => {
    expect(machineWords(machineNamed('cellar'), NOW).notes).toEqual(['Maintenance tomorrow 02:20 to tomorrow 06:20.']);
    expect(machineWords({ ...machineNamed('loft'), scheduled: false }, NOW)).toMatchObject({ idle: false, notes: ['Nothing here decides what runs when, so no run is listed.'] });
  });

  it('puts what runs and is held before the line', () => {
    expect(runsInOrder(machineNamed('cellar')).map((r) => r.id)).toEqual(['r-1', 'r-5', 'r-2', 'r-3', 'r-6']);
  });

  it('promises only a reserved start', () => {
    const [unit, held, nightly, trial, pack] = runsInOrder(machineNamed('cellar')).map((r) => runWhen(r, NOW));
    expect(unit).toEqual({ main: 'Done about 15:45', basis: 'from 14 earlier runs', tone: 'plain' });
    expect(held.main).toBe('Until it is let go');
    expect(nightly).toEqual({ main: 'Reserved, starts 15:45', basis: 'later work is held back until 19:20', tone: 'plain' });
    expect(trial.main).toBe('Start not known');
    expect(pack.main).toBe('Expected 18:20');
    expect(runWhen(run('r', 'R', { expectedEndAt: NOW - MIN }), NOW)).toMatchObject({ main: 'End not known', basis: 'runs longer than before' });
  });

  it('says what a run is doing and takes', () => {
    const [unit, held, nightly] = runsInOrder(machineNamed('cellar')).map((r) => runNote(r, NOW));
    expect([unit, held, nightly]).toEqual(['orchard-api, running for 20 min, 6 cores', 'Held, nothing runs in it, 8 cores', '1 in line, waiting: cores, 12 cores']);
    expect([0.45, 1, 1.02, 3.838].map((cores) => runNote(run('r', 'R', { state: 'held', cores }), NOW).split(', ').at(-1))).toEqual(['0.5 cores', '1 core', '1 core', '3.8 cores']);
  });
});

describe('an account', () => {
  const [claude, spare, codex, gemini] = mergeAccounts(scenes.busyLine().accounts);
  it('says what is left and when it ends, with the refill of the limit that ends it', () => {
    expect(accountNote(claude, NOW)).toBe('23% left');
    expect(accountNote(claude, NOW, true)).toBe('This PC: 23% left');
    expect(accountWhen(claude, NOW)).toEqual({ main: 'Empty 15:50 to 18:20', basis: "at today's pace, refills tomorrow 07:20", tone: 'trouble' });
    expect(accountWhen(spare, NOW).basis).toBe("at today's pace, refills Sat 15:20");
    expect(accountWhen(codex, NOW).main).toBe('Refills Fri 15:20');
    expect(accountWhen({ ...claude, emptyUntil: NOW - MIN }, NOW).main).toBe('May be empty by now');
  });
  it('that is used up has room again with the last of its used-up limits', () => {
    const limit = (name: string, refillsAt: number) => ({ name, leftPct: 0, refillsAt, oneModel: false });
    const spent = { ...codex, leftPct: 0, emptyFrom: null, emptyUntil: null, emptyLimit: null, refillsAt: NOW + HOUR, limits: [limit('5h', NOW + HOUR), limit('week', NOW + 5 * HOUR)] };
    expect(accountWhen(spent, NOW)).toEqual({ main: 'Refills 20:20', basis: 'nothing is left until then', tone: 'plain' });
  });
  it('that is used up is empty now, also when its week still has room and runs out later', () => {
    const limits = [{ name: '5h', leftPct: 0, refillsAt: NOW + HOUR, oneModel: false }, { name: 'week', leftPct: 30, refillsAt: NOW + 72 * HOUR, oneModel: false }];
    const spent = { ...codex, leftPct: 0, emptyFrom: NOW + 20 * HOUR, emptyUntil: NOW + 30 * HOUR, emptyLimit: 'week', refillsAt: NOW + HOUR, limits };
    expect(accountWhen(spent, NOW)).toEqual({ main: 'Refills 16:20', basis: 'nothing is left until then', tone: 'plain' });
  });
  it('that is not read is not counted as free', () => {
    expect(accountNote(gemini, NOW)).toBe('What is left is not known, so it is not counted as free');
    expect(accountWhen(gemini, NOW).main).toBe('Not known');
  });
});

describe('what it rests on', () => {
  it('says it in plain words, and each host\'s own with its name', () => {
    const lines = backlogLines(scenes.busyLine().backlog);
    const said = assumptions(lines, true);
    expect(said[0]).toMatch(/^Times are measured from 35 earlier pieces of backlog work/);
    expect(said).toContain('AI accounts are taken to go on at today\'s pace.');
    expect(said.at(-1)).toBe('cellar: 2 at once on this host, as set now, and nothing is added to the queue.');
    expect(assumptions([], false)[0]).toContain('No earlier backlog work has been measured');
  });
});
