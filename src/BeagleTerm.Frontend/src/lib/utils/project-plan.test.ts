import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { resolveFormats, useFormats } from './formats.svelte';
import {
  backlogLines, effectWords, finishWords, lateDetail, lateWords, likelyText, mergeAccounts, mergeMachines, mergeOverviews, mergePieces, piecesFrom, plannedWords, rangeText, silentHosts, sourcesOf, spanText, summarySourceOf,
  stageWords, stepMarks, whenText
} from './project-plan';
import {
  DAY, HOUR, LOCAL, MIN, NOW, ORCHARD, PASSKEYS, SECOND, SUGGESTS, account, counts, finish, host, late, machine, piece, planned, previewOf, project, range, scenes, stage, waiting
} from '$lib/components/plan/plan-fixtures';
import type { OverviewCounts, OverviewResult, ProjectOverview, WorkPiece, WorkStage } from '$lib/types/project-plan';

beforeEach(() => useFormats({ locale: 'en-GB', timeZone: 'UTC', hourCycle: 'h23', firstDay: 1 }));
afterEach(() => useFormats(resolveFormats()));

describe('several hosts, one window', () => {
  it('shows a project of two hosts once, and counts what both list once', () => {
    const o = mergeOverviews(scenes.normal().overview)!;
    expect(o.projects.map((p) => p.name)).toEqual(['orchard-api', 'tidepool', 'paperkite']);
    const orchard = o.projects[0];
    expect(orchard.parts).toEqual([{ hostKey: LOCAL, hostLabel: 'This PC', key: ORCHARD }, { hostKey: SECOND, hostLabel: 'cellar', key: ORCHARD }]);
    expect(orchard.counts).toMatchObject({ running: 1, queued: 1, needsYou: 1, pullRequests: 2, issues: 3 });
    expect(orchard.piecesTotal).toBe(4);
    const limits = orchard.pieces.find((p) => p.id === 'branch:feat/rate-limits')!;
    expect(limits.onHosts.map((h) => h.hostKey)).toEqual([LOCAL, SECOND]);
    expect(limits.terminals).toHaveLength(2);
    expect(o.projectsTotal).toBe(3);
  });

  it('keeps a repository without a remote apart by its host', () => {
    const s = scenes.normal();
    s.overview[1].result!.projects = s.overview[0].result!.projects.filter((p) => p.name === 'paperkite');
    const kites = mergeOverviews(s.overview)!.projects.filter((p) => p.name === 'paperkite');
    expect(kites.map((p) => p.key)).toEqual(['local:local|/home/mira/paperkite', `local:${SECOND}|/home/mira/paperkite`]);
  });

  it('takes the word of the host where most happens, and a piece somebody is on is not left alone', () => {
    const s = scenes.normal();
    const here = s.overview[0].result!.projects[0];
    const there = s.overview[1].result!.projects[0];
    const id = 'branch:fix/slow-login';
    there.pieces = [piece(id, 'Faster first sign-in', { stage: stage('branch', 'working') })];
    there.counts = { ...there.counts, running: 1, unattended: 0 };
    const merged = mergeOverviews(s.overview)!.projects[0];
    expect(merged.pieces.find((p) => p.id === id)).toMatchObject({ hostKey: SECOND, stage: { state: 'working', unattended: false } });
    expect(merged.counts).toMatchObject({ unattended: here.counts.unattended - 1, running: 2 });
  });

  it('names a trouble on GitHub once, and adds up only what is each host\'s own', () => {
    const s = scenes.normal();
    s.overview[1].result!.attention = { ...s.overview[0].result!.attention, needsYou: [], needsYouTotal: 0 };
    s.overview[1].result!.projects[0].counts.forAgents = 1;
    const o = mergeOverviews(s.overview)!;
    expect(o.forAgents.map((i) => i.number)).toEqual([36, 90]);
    expect(o.forAgentsTotal).toBe(2);
    expect(o.projects[0].counts.forAgents).toBe(1);
    expect(o.needsYouTotal).toBe(2);
    expect(o.needsYou[0]).toMatchObject({ projectKey: ORCHARD, hostKey: LOCAL });
  });

  it('says which sums are only the least there is', () => {
    const o = mergeOverviews(scenes.cutShort().overview)!;
    expect(o.projects.map((p) => p.counts.atLeast)).toEqual([['forAgents', 'running', 'unattended', 'piecesTotal'], [], []]);
    expect(o).toMatchObject({ forAgentsTotal: 13, forAgentsAtLeast: true, terminalsNotPlaced: 2 });
    // GitHub's own totals are of the read that is shown, not of every host's.
    const s = scenes.normal();
    s.overview[1].result!.projects[0].counts.atLeast = ['running', 'issues'];
    expect(mergeOverviews(s.overview)!.projects[0].counts.atLeast).toEqual(['running']);
  });

  it('takes the piece in the merge queue as next, with or without a time', () => {
    const s = scenes.cutShort();
    const [, tide] = s.overview[0].result!.projects;
    s.overview[1].result!.projects = [{ ...tide, next: { pieceId: 'branch:x', title: 'Sooner', finish: finish({ halfBy: NOW + MIN }) } }];
    expect(mergeOverviews(s.overview)!.projects[1].next).toMatchObject({ title: 'Compress old snapshots', finish: { state: 'no-basis' } });
  });

  it('counts a source that was never read as not known', () => {
    expect(mergeOverviews(scenes.noSources().overview)!.projects[0].counts.pullRequests).toBeNull();
    expect(mergeOverviews([host<OverviewResult>(null)])).toBeNull();
  });

  it('shows a machine once: a host that schedules first, then the newest', () => {
    const s = scenes.normal();
    const cellar = mergeMachines(s.machines).filter((m) => m.name === 'cellar');
    expect(cellar).toHaveLength(1);
    expect(cellar[0].runs).toHaveLength(3);
    s.machines[1].result = { ...s.machines[1].result!, schedules: false, machines: [machine('Cellar', [], { asOf: NOW })] };
    expect(mergeMachines(s.machines).find((m) => m.name.toLowerCase() === 'cellar')).toMatchObject({ hostKey: LOCAL, scheduled: true });
  });

  it('shows an account two hosts are signed in to once, by the newest reading, and knows both hosts', () => {
    const list = mergeAccounts(scenes.normal().accounts);
    expect(list.map((a) => [a.id, a.hostLabel])).toEqual([['claude-on-cellar', 'cellar'], ['codex', 'This PC'], ['gemini', 'This PC']]);
    expect(list.map((a) => a.onHosts.map((h) => h.hostLabel))).toEqual([['This PC', 'cellar'], ['This PC'], ['This PC']]);
    const s = scenes.normal();
    s.accounts[1].result!.accounts[0].asOf = NOW - HOUR;
    expect(mergeAccounts(s.accounts)[0]).toMatchObject({ id: 'claude-main', hostLabel: 'This PC' });
  });

  it('keeps two accounts apart where only their name is the same', () => {
    const there = (change: (a: ReturnType<typeof account>) => void) => {
      const s = scenes.normal();
      const a = structuredClone(s.accounts[1].result!.accounts[0]);
      change(a);
      s.accounts[1].result!.accounts = [a];
      return mergeAccounts(s.accounts).filter((x) => x.provider === 'claude').length;
    };
    expect(there(() => {})).toBe(1);
    expect(there((a) => { a.limits[0].refillsAt! += MIN; })).toBe(1);
    expect(there((a) => { a.limits[1].refillsAt! += HOUR; })).toBe(2);
    // Without a limit to compare, a name alone proves nothing.
    expect(there((a) => { a.limits = []; })).toBe(2);
    expect(there((a) => { a.name = 'Claude, other'; })).toBe(2);
    // A day that was over before the later reading says nothing; the week still does.
    expect(there((a) => { a.limits[0].refillsAt = NOW - HOUR; })).toBe(1);
    const both = mergeAccounts([host({ at: NOW, daemonInstanceId: 'a', available: true, text: null, accounts: [account('x', 'one', 'X'), account('x', 'two', 'X')] })]);
    expect(both).toHaveLength(2);
  });

  it('knows an account without figures by its name and whose address it is', () => {
    const on = (hostKey: string, ...list: Array<[string, string | null]>) => host({ at: NOW, daemonInstanceId: hostKey, available: true, text: null,
      accounts: list.map(([name, whose], i) => account(`${hostKey}-${i}`, 'claude', name, { whose })) }, { hostKey, label: hostKey });
    const names = (...hosts: Array<ReturnType<typeof on>>) => mergeAccounts(hosts).map((a) => a.name);
    expect(names(on('a', ['mira', 'acme']), on('b', ['mira', 'acme']))).toEqual(['mira']);
    expect(names(on('a', ['mira', 'acme']), on('b', ['mira', 'orchard']))).toEqual(['mira (acme)', 'mira (orchard)']);
    // One host has both, the other only one of them.
    expect(names(on('a', ['mira (acme)', 'acme'], ['mira (orchard)', 'orchard']), on('b', ['mira', 'orchard']))).toHaveLength(2);
    expect(names(on('a', ['mira', null]), on('b', ['mira', null]))).toHaveLength(2);
  });

  describe('one account on several hosts', () => {
    const on = (hostKey: string, ...list: Array<ReturnType<typeof account>>) =>
      host({ at: NOW, daemonInstanceId: hostKey, available: true, text: null, accounts: list }, { hostKey, label: hostKey });
    const week = (refillsAt: number) => [{ name: 'week', leftPct: 60, refillsAt, oneModel: false }];
    const seen = (...hosts: Array<ReturnType<typeof on>>) => mergeAccounts(hosts).map((a) => [a.name, a.onHosts.map((h) => h.hostLabel).sort().join('+')]);

    it('is one row by its identity, whatever the refills and names say', () => {
      const at = (id: string, refill: number, name = 'mira') => account(id, 'claude', name, { identity: 'x', limits: week(refill) });
      expect(seen(on('a', at('1', NOW + DAY)), on('b', at('2', NOW + 2 * DAY)), on('c', at('3', NOW + 3 * DAY, 'no name'))))
        .toEqual([['mira', 'a+b+c']]);
      // No limits and no address: a balance.
      const balance = (id: string) => account(id, 'opencode', 'credit', { identity: 'k', state: 'unknown', asOf: null, leftPct: null, refillsAt: null });
      expect(seen(on('a', balance('1')), on('b', balance('2')))).toEqual([['credit', 'a+b']]);
    });

    it('is two rows where the identities differ, even with one name, address and refill', () => {
      const of = (id: string, identity: string) => account(id, 'codex', 'mira', { identity, whose: 'acme', limits: week(NOW + DAY) });
      expect(seen(on('a', of('1', 'x')), on('b', of('2', 'y')))).toHaveLength(2);
    });

    it('takes in a daemon that does not say the identity, in any order', () => {
      const of = (id: string, identity: string | null) => account(id, 'claude', 'mira', { identity, limits: week(NOW + DAY) });
      const hosts = [on('old', of('1', null)), on('b', of('2', 'x')), on('c', of('3', 'x'))];
      expect(seen(...hosts)).toEqual([['mira', 'b+c+old']]);
      expect(seen(...hosts.reverse())).toEqual([['mira', 'b+c+old']]);
    });

    it('joins what one host lists as a number and as an address, once another host knows both', () => {
      const unread = { state: 'unknown', asOf: null, leftPct: null, refillsAt: null } as const;
      const gone = (id: string) => account(id, 'claude', 'no name', { identity: 'x', state: 'old', asOf: NOW - 9 * DAY });
      const declared = (id: string) => account(id, 'claude', 'mira', { whose: 'acme', ...unread });
      const known = account('k', 'claude', 'mira', { identity: 'x', whose: 'acme', limits: week(NOW + DAY) });
      const a = on('a', declared('1'), gone('2')), b = on('b', gone('3'), declared('4')), c = on('c', known);
      expect(seen(a, b, c)).toEqual([['mira', 'a+b+c']]);
      expect(mergeAccounts([c, b, a])).toMatchObject([{ id: 'k', whose: 'acme', leftPct: 60 }]);
      // Nobody knows both: nothing shows that they are one.
      expect(seen(a)).toHaveLength(2);
    });

    it('does not take a limit nobody has begun to use for another account', () => {
      const idle = (id: string, asOf: number, whose: string | null) =>
        account(id, 'agy', 'mira', { whose, asOf, limits: week(asOf + 5 * HOUR) });
      expect(seen(on('a', idle('1', NOW - 20 * MIN, 'acme')), on('b', idle('2', NOW, 'acme')))).toEqual([['mira', 'a+b']]);
      // It proves nothing either.
      expect(seen(on('a', idle('1', NOW - 20 * MIN, null)), on('b', idle('2', NOW, null)))).toHaveLength(2);
    });
  });

  it('keeps each host\'s line of work, and says which hosts are silent', () => {
    expect(backlogLines(scenes.normal().backlog).map((l) => l.hostLabel)).toEqual(['This PC', 'cellar']);
    expect(silentHosts(scenes.hostAway().overview)).toMatchObject([{ hostLabel: 'cellar', text: 'The host did not answer in time', older: false }]);
    expect(silentHosts(scenes.olderHost().overview)[0]).toMatchObject({ older: true });
  });

  it('does not count twice what one host did not list, and says the number is the least', () => {
    const s = scenes.normal();
    const [here, there] = s.overview.map((h) => h.result!.projects[0]);
    // The second host has the same pieces and more, but lists one of them.
    there.piecesTotal = 6;
    there.counts = { ...there.counts, running: 1, queued: 1, unattended: 4 };
    const p = mergeOverviews(s.overview)!.projects[0];
    expect(p.piecesTotal).toBe(6);
    expect(p.counts).toMatchObject({ running: 1, queued: 1 });
    // Listed in full where it runs, so that number is exact; the others are not.
    expect(p.counts.atLeast).toEqual(['queued', 'unattended', 'piecesTotal']);
    // Up to 2 of the 4 nobody is on there may be the two others that this host has somebody on.
    expect(here).toMatchObject({ piecesTotal: 4, counts: { unattended: 1 } });
    expect(p.counts.unattended).toBe(2);

    // A host with nothing of its own open can have none of them twice.
    here.pieces = []; here.piecesTotal = 0; here.counts = { ...here.counts, running: 0, queued: 0, unattended: 0 };
    const alone = mergeOverviews(s.overview)!.projects[0];
    expect(alone.piecesTotal).toBe(6);
    expect(alone.counts.atLeast).toEqual([]);
  });

  it('counts nothing as sure that a piece not listed may say something else of', () => {
    const at = (id: string, o: Partial<WorkStage> = {}) => piece(id, id, { stage: stage('branch', 'draft', o) });
    const alone = { unattended: true };
    const fill = Array.from({ length: 12 }, (_, i) => at(`f${i}`));
    const merged = (here: ProjectOverview, there: ProjectOverview, silent = false) => {
      const s = scenes.normal();
      s.overview[0].result!.projects = [here];
      s.overview[1].result!.projects = [there];
      if (silent) s.overview[1].error = 'The host is not connected';
      return mergeOverviews(s.overview)!.projects[0].counts;
    };
    const of = (pieces: WorkPiece[], piecesTotal: number, c: Partial<OverviewCounts>) => project('origin:github.com/acme/orchard-api', 'orchard-api', pieces, { piecesTotal, counts: counts(c) });
    // The one it does not list may be x, with an agent there.
    const one = merged(of([at('x', alone)], 1, { unattended: 1 }), of(fill, 13, { unattended: 0 }));
    expect([one.unattended, one.atLeast.includes('unattended')]).toEqual([0, true]);
    // Of the three it does not list two may be x and y, with agents there; the third has nobody.
    const two = merged(of([at('x', alone), at('y', alone)], 2, { unattended: 2 }), of(fill, 15, { unattended: 1 }));
    expect([two.unattended, two.atLeast.includes('unattended')]).toEqual([1, true]);
    // What a silent host does not list takes nothing from one that answers.
    const three = merged(of([at('x', alone)], 1, { unattended: 1 }), of(fill, 13, { unattended: 0 }), true);
    expect([three.unattended, three.atLeast.includes('unattended')]).toEqual([1, false]);
    // And a piece it said was running may be any this host knows better.
    const four = merged(of([at('x')], 1, {}), of(fill, 13, { running: 1 }), true);
    expect([four.running, four.atLeast.includes('running')]).toEqual([0, true]);
    // No host says of any piece that nobody is on it: then there is none, however many are not listed.
    const five = merged(of([at('x')], 1, {}), of(fill, 13, { running: 1 }));
    expect([five.unattended, five.atLeast.includes('unattended')]).toEqual([0, false]);
  });

  it('does not add up troubles that two hosts may both have', () => {
    const s = scenes.normal();
    for (const h of s.overview) h.result!.attention.forAgentsTotal = 30;
    for (const h of s.overview) h.result!.projects[0].counts.forAgents = 30;
    const o = mergeOverviews(s.overview)!;
    expect(o).toMatchObject({ forAgentsTotal: 30, forAgentsAtLeast: true });
    expect(o.projects[0].counts.forAgents).toBe(30);
    expect(o.projects[0].counts.atLeast).toContain('forAgents');
  });

  it('marks what waited on a silent host, and takes a trouble both have from the one that answers', () => {
    const s = scenes.normal();
    const item = waiting('conflicts', 'It cannot be merged', { key: s.overview[0].result!.projects[0].key, number: 36 });
    for (const h of s.overview) Object.assign(h.result!.attention, { needsYou: [], forAgents: [item], forAgentsTotal: 1 });
    s.overview[0].error = 'The host is not connected';
    expect(mergeOverviews(s.overview)!.forAgents).toMatchObject([{ hostKey: SECOND }]);
    s.overview[1].result!.attention.forAgents = [];
    // It names less than it counts, so it may be one of those.
    expect(mergeOverviews(s.overview)!.forAgents).toMatchObject([{ hostKey: LOCAL, old: true }]);
  });

  it('drops a trouble on GitHub that only a silent host still names, where one that answers has read GitHub', () => {
    const s = scenes.normal();
    const [away, here] = s.overview;
    const key = away.result!.projects[0].key;
    const item = waiting('conflicts', 'It cannot be merged', { key, number: 36 });
    Object.assign(away.result!.attention, { needsYou: [], forAgents: [item], forAgentsTotal: 1 });
    Object.assign(here.result!.attention, { needsYou: [], forAgents: [], forAgentsTotal: 0 });
    away.result!.projects[0].counts.forAgents = 1;
    here.result!.projects[0].counts.forAgents = 0;
    away.error = 'The host is not connected';
    here.result!.projects[0].github = { ...here.result!.projects[0].github, state: 'ok', readAt: away.result!.projects[0].github.readAt };
    const gone = mergeOverviews(s.overview)!;
    expect([gone.forAgents, gone.forAgentsTotal, gone.projects[0].counts.forAgents]).toEqual([[], 0, 0]);
    // Read before the silent host found it, the answer knows nothing of it yet.
    const github = { ...here.result!.projects[0].github };
    here.result!.projects[0].github = { ...github, readAt: away.result!.projects[0].github.readAt! - 1 };
    expect(mergeOverviews(s.overview)!.forAgents).toHaveLength(1);
    // One that could not read GitHub can't say that it is over.
    here.result!.projects[0].github = { ...github, state: 'failed' };
    const kept = mergeOverviews(s.overview)!;
    expect([kept.forAgents.length, kept.forAgentsTotal, kept.projects[0].counts.forAgents]).toEqual([1, 1, 1]);
  });

  it('names nothing as next that only a silent host said', () => {
    const s = scenes.normal();
    const next = (title: string, halfBy: number) => ({ pieceId: `branch:${title}`, title, finish: finish({ halfBy, mostBy: halfBy + HOUR }) });
    s.overview[0].result!.projects[0].next = next('soon', NOW + HOUR);
    s.overview[1].result!.projects[0].next = next('later', NOW + 5 * HOUR);
    const said = () => mergeOverviews(s.overview)!.projects[0].next?.title ?? null;
    expect(said()).toBe('soon');
    s.overview[0].error = 'The host is not connected';
    expect(said()).toBe('later');
    s.overview[1].result!.projects[0].next = null;
    expect(said()).toBeNull();
  });

  it('is as old as the hosts that answer, not as one that is silent', () => {
    const s = scenes.normal();
    Object.assign(s.overview[1], { error: 'The host is not connected', away: true });
    Object.assign(s.overview[1].result!, { at: NOW - 5 * HOUR, reading: 2 });
    expect(mergeOverviews(s.overview)).toMatchObject({ at: s.overview[0].result!.at, reading: 0 });
    s.overview[0].error = 'The host did not answer in time';
    expect(mergeOverviews(s.overview)!.at).toBe(NOW - 5 * HOUR);
  });

  it('believes a host that answers before one that is silent now', () => {
    const s = scenes.normal();
    const id = 'branch:fix/slow-login';
    s.overview[1].result!.projects[0].pieces = [piece(id, 'Faster first sign-in', { stage: stage('branch', 'working') })];
    const stageOf = () => mergeOverviews(s.overview)!.projects[0].pieces.find((p) => p.id === id)!;
    expect(stageOf()).toMatchObject({ hostKey: SECOND, stage: { state: 'working' } });
    s.overview[1].error = 'The host is not connected';
    // Nor does its word that somebody was on it count.
    expect(stageOf()).toMatchObject({ hostKey: LOCAL, stage: { unattended: true } });
    expect(stageOf().onHosts).toMatchObject([{ hostKey: LOCAL }, { hostKey: SECOND, old: true }]);
  });
});

describe('times', () => {
  it('writes a span', () => {
    expect([30_000, 52 * MIN, 3 * HOUR + 12 * MIN, 3 * HOUR + 3 * MIN, DAY, 36 * HOUR].map(spanText)).toEqual(['1 min', '52 min', '3 h 12 min', '3 h', '1 day', '1.5 days']);
  });

  it('writes a range to ten minutes and names a day once', () => {
    expect(rangeText(NOW + 91 * MIN, NOW + 4 * HOUR + 3 * MIN, NOW)).toBe('16:50 to 19:20');
    expect(rangeText(NOW + 18 * HOUR, NOW + 20 * HOUR, NOW)).toBe('tomorrow 09:20 to 11:20');
    expect(rangeText(NOW + 6 * HOUR, NOW + 18 * HOUR, NOW)).toBe('21:20 to tomorrow 09:20');
    expect(rangeText(NOW + HOUR, NOW + HOUR + MIN, NOW)).toBe('16:20');
    expect(whenText(NOW + 2 * DAY, NOW)).toBe('Fri 15:20');
  });

  it('knows tomorrow where the clock changes', () => {
    useFormats({ locale: 'en-GB', timeZone: 'Europe/Berlin', hourCycle: 'h23', firstDay: 1 });
    // Sunday 29 March 2026 has 23 hours there, Sunday 25 October 25.
    const saturday = Date.UTC(2026, 2, 28, 22, 30); // 23:30
    expect(whenText(Date.UTC(2026, 2, 29, 21, 45), saturday)).toBe('tomorrow 23:45');
    expect(whenText(Date.UTC(2026, 2, 29, 22, 15), saturday)).toBe('Mon 00:15');
    const sunday = Date.UTC(2026, 9, 24, 22, 10); // 00:10
    expect(whenText(Date.UTC(2026, 9, 25, 23, 30), sunday)).toBe('tomorrow 00:30');
    expect(whenText(Date.UTC(2026, 9, 25, 22, 30), sunday)).toBe('23:30');
  });

  it('does not round what is ahead into the past', () => {
    const now = NOW + 2 * MIN; // 15:22
    expect(likelyText(range(now - HOUR, now + MIN), now)).toBe('by 15:30');
    expect(likelyText(range(now + MIN, null), now)).toBe('not before 15:30');
    expect(rangeText(now + MIN, now + HOUR, now)).toBe('15:30 to 16:20');
  });

  it('does not promise what is already past', () => {
    expect(likelyText(range(NOW - HOUR, NOW + HOUR), NOW)).toBe('by 16:20');
    expect(likelyText(range(NOW - 2 * HOUR, NOW - HOUR), NOW)).toBe('by now');
    expect(likelyText(range(NOW + HOUR, null), NOW)).toBe('not before 16:20');
    expect(likelyText(range(NOW - HOUR, null), NOW)).toBeNull();
    expect(likelyText(null, NOW)).toBeNull();
  });
});

describe('a stage', () => {
  it('marks what is behind, where it stands, what is ahead and what nobody proved', () => {
    const marks = (s: Parameters<typeof stepMarks>[0]) => stepMarks(s).map((m) => m.mark);
    expect(marks(stage('checks', 'checks-running'))).toEqual(['done', 'done', 'done', 'now', 'todo']);
    expect(marks(stage('checks', 'conflicts', { done: ['branch', 'pull-request'] }))).toEqual(['unknown', 'done', 'done', 'stopped', 'todo']);
    expect(marks(stage('branch', 'waits-for-user'))).toEqual(['done', 'you', 'todo', 'todo', 'todo']);
    expect(marks(null)).toEqual(Array(5).fill('unknown'));
    expect(stepMarks(stage('branch', 'waits-for-user'))[1].words).toBe('Branch: waits for you');
  });

  it('says it in words', () => {
    expect(stageWords(stage('branch', 'waits-for-user', { since: NOW - 52 * MIN }), NOW)).toEqual({ text: 'Waits for you, 52 min', tone: 'need' });
    expect(stageWords(stage('checks', 'conflicts', { since: NOW - 26 * HOUR, unattended: true }), NOW)).toEqual({ text: 'Has conflicts, nobody on it for 1.1 days', tone: 'trouble' });
    expect(stageWords(stage('branch', 'working'), NOW).text).toBe('Agent at work');
    expect(stageWords(stage('merge', 'waits-for-release'), NOW).text).toBe('Waits for release');
    expect(stageWords(null, NOW).text).toBe('Stage not known');
  });

  it('never shows what stands still as running, nor says when it is done', () => {
    const still = (at: 'checks' | 'merge', unattended = false) => stage(at, 'stalled', { since: NOW - 3 * HOUR, unattended });
    expect(stepMarks(still('checks')).map((m) => m.mark)).toEqual(['done', 'done', 'done', 'still', 'todo']);
    expect(stepMarks(still('merge'))[4].words).toBe('Merge: stands still');
    expect(stageWords(still('checks'), NOW)).toEqual({ text: 'Checks stand still, 3 h', tone: 'quiet' });
    expect(stageWords(still('merge', true), NOW).text).toBe('Merge queue stands still, 3 h, nobody on it');
    expect(finishWords({ finish: finish(), stage: still('checks') }, NOW)).toEqual({ main: 'Not moving', basis: 'no time until it goes on', tone: 'quiet' });
    const o = mergeOverviews(scenes.standsStill().overview)!;
    expect(o.projects.find((p) => p.name === 'tidepool')).toMatchObject({ next: null, counts: { running: 1 } });
  });
});

describe('when it is done', () => {
  const words = (f: ReturnType<typeof finish> | null, s = stage('checks', 'checks-running')) => finishWords({ finish: f, stage: s }, NOW);
  it('gives a range with what it rests on, or says that there is none', () => {
    expect(words(finish())).toEqual({ main: '16:50 to 19:20', basis: 'from 27 merged pull requests', tone: 'plain' });
    expect(words(finish({ state: 'no-basis', halfBy: null, mostBy: null })).main).toBe('No basis yet');
    expect(words(finish({ state: 'longer-than-usual', longer: 2, startedAt: NOW - 3 * DAY }))).toEqual({
      main: 'Open longer than usual', basis: 'from 2 merged pull requests, 3 days so far', tone: 'trouble'
    });
    expect(words(null, stage('branch', 'waits-for-user'))).toEqual({ main: 'After you answer', basis: null, tone: 'need' });
    expect(words(finish(), stage('checks', 'conflicts', { unattended: true })).main).toBe('Not moving');
    expect(words(null, stage('task', 'queued')).main).toBe('Not started');
  });

  it('says of an item in line when it ends, or starts, or neither', () => {
    expect(plannedWords(planned('a', 'A'), NOW).main).toBe('18:20 to 20:20');
    expect(plannedWords(planned('a', 'A', { ends: null, unknown: 'no-basis' }), NOW)).toMatchObject({ main: 'Starts 16:20 to 17:20', basis: 'no basis for its end yet' });
    expect(plannedWords(planned('a', 'A', { starts: null, ends: null, unknown: 'paused' }), NOW).main).toBe('Paused');
    expect(plannedWords(planned('a', 'A', { starts: null, ends: null, unknown: 'no-place' }), NOW).main).toBe('When a place frees');
  });

  it('says what a move does, from the daemon\'s own before and after', () => {
    const before = scenes.normal().backlog[0].result!;
    const after = previewOf(before, { id: 'b-digest', beforeId: 'b-load' });
    const of = (id: string) => effectWords(after.items.find((i) => i.id === id)!);
    expect(of('b-digest')).toEqual({ text: '1 h to 4 h sooner', effect: 'earlier' });
    expect(of('b-load')).toEqual({ text: '1 h to 4 h later', effect: 'later' });
    expect(of('b-guide')).toBeNull();
    expect(effectWords(planned('a', 'A', { effect: 'later' }))).toEqual({ text: 'later', effect: 'later' });
  });
});

describe('late', () => {
  const issues = [{ number: 12, title: 'x', url: null, by: 'pull-request' }, { number: 13, title: 'y', url: null, by: 'backlog' }];
  it('says since when, by what, and what waits for it', () => {
    expect(lateWords(piece('a', 'A', { late: late({ by: 'date', limitAt: Date.UTC(2026, 2, 10), milestone: 'Spring release' }), issues }), NOW))
      .toEqual({ since: 'Late since 10 Mar', by: 'by the date of Spring release', holds: 'holds up Spring release and issue #12' });
    expect(lateWords(piece('a', 'A', { late: late() }), NOW)).toEqual({ since: 'Late since Tue 19:20', by: 'open longer than usual here', holds: null });
  });
  it('says nothing on a row that is in time, cannot be judged, or was not judged', () => {
    for (const l of [null, late({ state: 'in-time' }), late({ state: 'no-basis' })]) expect(lateWords(piece('a', 'A', { late: l }), NOW)).toBeNull();
  });
  it('gives the basis in a detail, and why there is none', () => {
    expect(lateDetail(piece('a', 'A', { late: late({ waitedMs: 3 * HOUR }) }), NOW)?.more).toEqual([
      '8 in 10 merged pull requests here were done in less time, measured on 41.', 'An agent on it waited for you for at least 3 h of that time.']);
    expect(lateDetail(piece('a', 'A', { late: late({ state: 'in-time', limitAt: NOW + 2 * HOUR }) }), NOW)?.text).toBe('In time. It is late from 17:20 on');
    expect(lateDetail(piece('a', 'A', { late: late({ state: 'no-basis', by: null, limitAt: null, missing: 'too-few-merged' }) }), NOW)?.text)
      .toBe('Whether it is late cannot be said yet: fewer than 3 merged pull requests to compare with');
    expect(lateDetail(piece('a', 'A'), NOW)).toBeNull();
  });
  it('keeps a first commit that is still being read apart from no basis', () => {
    const none = finish({ state: 'no-basis', startedAt: null, halfBy: null, mostBy: null });
    const without = (missing: string) => piece('a', 'A', { finish: none, late: late({ state: 'no-basis', by: null, limitAt: null, samples: null, missing }) });
    expect(lateDetail(without('merged-not-read'), NOW)?.text).toBe('Whether it is late cannot be said yet: no merged pull requests were read to compare with');
    expect(finishWords(without('merged-not-read'), NOW)).toEqual({ main: 'No basis yet', basis: 'no merged pull requests were read to compare with', tone: 'quiet' });
    expect(lateDetail(without('start-not-read'), NOW)?.text).toBe('Whether it is late is not known yet: its first commit is still being read');
    expect(finishWords(without('start-not-read'), NOW)).toEqual({ main: 'Not read yet', basis: 'its first commit is still being read', tone: 'quiet' });
    expect(finishWords(without('start-unknown'), NOW).basis).toBe('its first commit is not known');
    expect(finishWords(without('too-few-merged'), NOW)).toMatchObject({ main: 'No basis yet', basis: 'too few merged pull requests to compare' });
  });
  it('says that an earlier date may come, and from when a branch name used again counts', () => {
    const unread = 'It closes more issues than were read, so another of them may have an earlier date.';
    for (const state of ['late', 'in-time', 'no-basis']) expect(lateDetail(piece('a', 'A', { late: late({ state, by: 'date', ofThoseRead: true }) }), NOW)?.more).toContain(unread);
    expect(lateDetail(piece('a', 'A', { late: late(), mergedBefore: { number: 22, title: 'x', mergedAt: NOW - DAY, by: 'branch' } }), NOW)?.more)
      .toContain('Its branch name was used before. The time counts from its first commit after #22 was merged.');
  });
  it('is late by the word of one host, in the list as in the count', () => {
    const of = (state: string) => project(ORCHARD, 'orchard-api', [piece('a', 'A', { late: late({ state }), stage: stage('checks', 'checks-running') })],
      { counts: counts({ running: 1, late: state === 'late' ? 1 : 0 }) });
    for (const [here, there] of [['in-time', 'late'], ['late', 'in-time']]) {
      const s = scenes.normal();
      s.overview[0].result!.projects = [of(here)];
      s.overview[1].result!.projects = [of(there)];
      const [p] = mergeOverviews(s.overview)!.projects;
      expect([p.pieces[0].late?.state, p.counts.late, p.counts.atLeast]).toEqual(['late', 1, []]);
      // One that is silent now does not make it late against one that answers.
      s.overview[there === 'late' ? 1 : 0].error = 'The host is not connected';
      const [q] = mergeOverviews(s.overview)!.projects;
      expect([q.pieces[0].late?.state, q.counts.late, q.counts.atLeast]).toEqual(['in-time', 0, []]);
    }
  });

  it('counts a late piece of two hosts once, and nothing where no host judges', () => {
    const counts = (name: 'normal' | 'lateWork') => mergeOverviews(scenes[name]().overview)!.projects.map((p) => p.counts.late);
    expect(counts('lateWork')).toEqual([2, null, null]);
    expect(counts('normal')).toEqual([null, null, null]);
  });
});

describe('the line of sources', () => {
  const texts = (s: ReturnType<typeof scenes.normal>) => sourcesOf(s, NOW).map((x) => `${x.state} ${x.label}: ${x.text}`);
  it('says how old each is', () => {
    expect(texts(scenes.normal())).toEqual([
      'ok GitHub: read 2 min ago', 'off Tasks: No task tracker is connected on this host', 'ok Machines: read just now', 'ok AI accounts: read 4 min ago'
    ]);
    expect(texts(scenes.oldData())[0]).toBe('old GitHub: GitHub was not reached (2 of 3 projects), last read 1.1 days ago');
  });
  it('is quiet about what a lone laptop does not have', () => {
    expect(sourcesOf(scenes.noSources(), NOW).every((x) => x.state === 'off')).toBe(true);
    expect(sourcesOf(scenes.empty(), NOW).map((x) => x.id)).toEqual(['machines', 'accounts']);
  });
  it('says when a source that is held back is read again', () => {
    expect(texts(scenes.heldBack())[0])
      .toBe('old GitHub: Read less often for now, so your GitHub login keeps requests for your own use (2 of 3 projects), it is read again from 16:10, last read 3 h ago');
    const s = scenes.heldBack();
    for (const p of s.overview[0].result!.projects) p.github = { ...p.github, resumesAt: null };
    expect(texts(s)[0]).not.toContain('again');
  });
  it('names a host that gave no answer', () => {
    expect(texts(scenes.hostAway()).at(-1)).toBe('error cellar: The host did not answer in time');
    expect(texts(scenes.olderHost()).at(-1)).toBe('off cellar: needs a newer BeagleTerm to show this');
  });
});

describe('the terminals and checks among the sources', () => {
  const read = (ago: number) => ({ at: NOW - ago, error: null });

  it('says its age as the other sources do', () => {
    expect(summarySourceOf([read(3 * MIN), read(0)], null, NOW)).toEqual({ id: 'summary', label: 'Terminals and checks', state: 'ok', text: 'read 3 min ago' });
    expect(summarySourceOf([read(20 * MIN)], null, NOW)?.state).toBe('old');
    expect(summarySourceOf([], null, NOW)).toBeNull();
  });

  it('is old when a read failed, with why and when it was read last', () => {
    expect(summarySourceOf([read(4 * MIN)], 'The computer did not answer in time.', NOW))
      .toMatchObject({ state: 'old', text: 'The computer did not answer in time, last read 4 min ago' });
    expect(summarySourceOf([read(0), { at: NOW - 4 * MIN, error: 'The connection was lost.' }], null, NOW))
      .toMatchObject({ state: 'old', text: 'The connection was lost (1 of 2 computers), last read 4 min ago' });
    expect(summarySourceOf([], 'The connection was lost.', NOW)).toMatchObject({ state: 'error', text: 'The connection was lost' });
    expect(summarySourceOf([{ at: null, error: 'This host is too old', unsupported: true }], null, NOW)).toMatchObject({ state: 'off', text: 'This host is too old' });
  });
});

describe('the goal of a piece two hosts have', () => {
  it('comes with its own choice, from a host where the user chose', () => {
    const at = (hostKey: string, o: Partial<WorkPiece>) => piecesFrom([{ ...PASSKEYS, goal: null, goalChoice: null, ...o }], { hostKey, hostLabel: hostKey });
    const goal = PASSKEYS.goal!;
    expect(mergePieces([at('a', {}), at('b', { goal, goalChoice: 'v-2' })])).toMatchObject([{ goal, goalChoice: 'v-2', goalHost: 'b' }]);
    // Taken off on the first host: its choice, without the goal the other still shows.
    expect(mergePieces([at('a', { goalChoice: 'v-3' }), at('b', { goal, goalChoice: 'v-2' })])).toMatchObject([{ goal: null, goalChoice: 'v-3', goalHost: 'a' }]);
  });

  it('keeps with each suggestion the host that can take it', () => {
    const at = (hostKey: string, id: string) => piecesFrom([{ ...PASSKEYS, suggestions: [{ ...SUGGESTS, id }] }], { hostKey, hostLabel: hostKey });
    expect(mergePieces([at('a', 'sg-1'), at('b', 'sg-2')])[0].suggestions).toMatchObject([{ id: 'sg-1', hostKey: 'a' }, { id: 'sg-2', hostKey: 'b' }]);
  });
});
