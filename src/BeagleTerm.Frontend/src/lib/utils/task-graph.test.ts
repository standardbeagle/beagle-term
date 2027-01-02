import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { GRAPH_TASKS, graphTask, needs, sameFiles, taskGraph } from '$lib/components/plan/graph-fixtures';
import { LOCAL, NOW, ORCHARD, SECOND, TIDEPOOL, host } from '$lib/components/plan/plan-fixtures';
import { resolveFormats, useFormats, viewerFormats } from './formats.svelte';
import { parseTaskGraph } from './task-graph-parse';
import { countsOf, finishedToday, groupTasks, isHit, pictureOf, spokenTask, taskLine, whyLine, type GroupBy } from './task-graph';
import { windowKeyOf } from './rail-projects';

const before = viewerFormats();
beforeEach(() => useFormats(resolveFormats({ locale: 'en-GB', timeZone: 'UTC' })));
afterEach(() => useFormats(before));

const all = () => pictureOf([host(taskGraph())]);
const names = (by: GroupBy) => groupTasks(all().tasks, by).map((g) => `${g.name}: ${g.open.length}+${g.finished.length}`);
const find = (id: string) => all().tasks.find((t) => t.id === id)!;

describe('the picture of tasks', () => {
  it('puts the tasks of every host side by side, and never joins two hosts with a wait', () => {
    const there = taskGraph({ tasks: [graphTask('b-store', 'The same id elsewhere')], waits: [], chains: [{ project: null, holds: 9, ids: ['b-store'] }] });
    const p = pictureOf([host(taskGraph()), host(there, { hostKey: SECOND }), host<typeof there>(null, { hostKey: 'gone', error: 'x' })]);
    expect(p.tasks).toHaveLength(13);
    expect(new Set(p.tasks.map((t) => t.key)).size).toBe(13);
    expect(p.links.every((l) => l.from.split(' ')[0] === l.to.split(' ')[0])).toBe(true);
    expect(p.chain).toEqual({ holds: 9, keys: [`${SECOND} b-store`] });
  });

  it('shows one project, with what it waits for in another', () => {
    const g = taskGraph();
    g.waits.push(needs('b-sync', 'b-prices'), needs('b-maps', 'b-prices', false));
    const p = pictureOf([host(g)], windowKeyOf(ORCHARD, LOCAL));
    expect(p.tasks.filter((t) => t.projectName === 'tidepool').map((t) => t.id)).toEqual(['b-sync']);
    expect(p.chain?.holds).toBe(4);
    expect(pictureOf([host(g)], windowKeyOf(TIDEPOOL, LOCAL)).chain).toBeNull();
  });

  it('groups by each thing it can be grouped by, with the finished ones apart', () => {
    expect(names('project')).toEqual(['orchard-api: 8+2', 'tidepool: 2+0']);
    expect(names('kind')).toEqual(['Features: 5+0', 'Fixes: 2+1', 'Refactoring: 1+1', 'Docs: 1+0', 'Tests: 1+0']);
    expect(names('state')).toEqual(['Needs you: 1+0', 'Running: 2+0', 'Ready to start: 1+0', 'Being merged: 1+0', 'Waits: 5+0', 'Finished: 0+2']);
    expect(names('machine')).toEqual(['No computer chosen: 7+1', 'laptop: 2+1', 'cellar: 1+0']);
    expect(names('agent')).toEqual(['Claude, opus: 8+2', 'Antigravity: 1+0', 'Claude, sonnet: 1+0']);
    expect(names('none')).toEqual([': 10+2']);
  });

  it('keeps two projects of one name apart', () => {
    const twins = pictureOf([host(taskGraph({ tasks: [graphTask('a', 'A'), graphTask('b', 'B', { project: 'folder:/other/orchard-api' })], waits: [], chains: [] }))]);
    expect(groupTasks(twins.tasks, 'project').map((g) => g.name)).toEqual(['orchard-api', 'orchard-api']);
  });

  it('says where each stands and why', () => {
    const line = (id: string) => taskLine(find(id), NOW);
    expect(line('b-store')).toMatch(/^Unit tests runs on cellar, likely until /);
    expect(line('b-sync')).toBe('At work on laptop, since 14:50');
    expect(line('b-limits')).toBe('Waits to reach main');
    expect(line('b-prices')).toBe('Starts when a place is free');
    expect(line('b-done')).toBe('Finished 13:20');
    expect(taskLine({ ...find('b-done'), solved: false }, NOW)).toBe('Ended without being solved 13:20');
    const queued = { machine: 'attic', state: 'waiting', label: 'browser tests', waitingOn: 'room', startsAt: null, endsAt: null };
    expect(taskLine({ ...find('b-store'), run: queued }, NOW)).toBe('Browser tests waits on attic for room');
    expect(countsOf(all().tasks)).toBe('1 needs you, 2 running, 1 ready, 1 being merged, 5 wait');
  });

  it('tells a result apart from the same files, and says it all to a screen reader', () => {
    const why = (id: string, reason: string | null) => whyLine({ ...find(id), reason }, all());
    expect(why('b-load', null)).toBe('It needs the result of “Passkey sign-in”');
    expect(why('b-links', null)).toBe('It changes the same files as “Passkey sign-in”');
    // The daemon's reason comes first, and is not said twice.
    expect(why('b-links', '“Passkey sign-in” changes 4 of the same files')).toBe('“Passkey sign-in” changes 4 of the same files');
    expect(why('b-load', 'You put it back.')).toBe('You put it back. It also needs the result of “Passkey sign-in”');
    // That result is there: only the order was ever left.
    expect(why('b-prices', null)).toBe('');
    expect(spokenTask(find('b-passkeys'), all(), NOW)).toBe('orchard-api. It needs the result of "One session store for every region". 3 tasks wait for it');
  });

  it('finds by title, project, type, state and machine, in any order', () => {
    const hits = (q: string) => all().tasks.filter((t) => isHit(t, q)).map((t) => t.id);
    expect(hits('fixes orchard mails')).toEqual(['b-links', 'b-done']);
    expect(hits('tidepool running')).toEqual(['b-sync']);
    expect(hits('nothing such')).toEqual([]);
    expect(finishedToday(all().tasks, NOW).map((t) => t.id)).toEqual(['b-done']);
  });
});

describe('the answer as it came', () => {
  it('leaves out what has no id, and keeps a word it does not know', () => {
    const g = parseTaskGraph({ at: 1, tasks: [{ id: 'a', project: 'p', state: 'resting', run: 'x' }, { title: 'no id' }, null], waits: [{ from: 'a', to: 'b', kind: 'files' }, { from: 'a' }], chains: 'x' });
    expect(g.tasks).toMatchObject([{ id: 'a', title: 'a', state: 'resting', kind: 'other', run: null, holds: 0 }]);
    expect(g.waits).toEqual([{ from: 'a', to: 'b', kind: 'files', open: false, files: null }]);
    expect(g.chains).toEqual([]);
    expect(parseTaskGraph(JSON.parse(JSON.stringify(taskGraph())))).toEqual(taskGraph());
    expect(Object.keys(GRAPH_TASKS)).toHaveLength(12);
    expect(sameFiles('a', 'b').kind).toBe('files');
  });
});
