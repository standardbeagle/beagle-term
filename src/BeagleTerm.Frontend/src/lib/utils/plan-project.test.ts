import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { resolveFormats, useFormats } from './formats.svelte';
import {
  agentCounts, agentTimes, countLines, failingChecks,
  backlogOf, checksHere, checksWords, issueWords, mergedWords, mergeWork, missingLinks, missingSource, nextStep, placeWords, proofWords, pullRequestWords, readNote, runsOf, runWords, standsStill, taskWords,
  terminalsHere, trendWords
} from './plan-project';
import { backlogLines, mergeMachines, mergeOverviews } from './project-plan';
import { HOUR, LOCAL, MIN, NO_CHECKS, NOW, ORCHARD, PAPERKITE, SECOND, TIDEPOOL, host, planned, pullRequest, run, scenes, task, workAt, type PlanScene } from '$lib/components/plan/plan-fixtures';
import { windowKeyOf } from './rail-projects';
import type { WorkResult } from '$lib/types/project-plan';
import type { ProjectCounts, ProjectView } from '$lib/types/project-summary';

beforeEach(() => useFormats({ locale: 'en-GB', timeZone: 'UTC', hourCycle: 'h23', firstDay: 1 }));
afterEach(() => useFormats(resolveFormats()));

const answers = (s: PlanScene, key: string) => [host(s.work[workAt(LOCAL, key)] ?? null), ...(s.work[workAt(SECOND, key)] ? [host(s.work[workAt(SECOND, key)], { hostKey: SECOND, label: 'cellar' })] : [])];
const s = scenes.normal();
const orchard = mergeWork(answers(s, ORCHARD))!;
const tidepool = mergeWork(answers(s, TIDEPOOL))!;
const projects = mergeOverviews(s.overview)!.projects;

describe('one project of several hosts', () => {
  it('has each piece once, and the read of GitHub and the tracker that knows most', () => {
    expect(orchard.pieces.map((p) => p.title)).toEqual(['Move sign-in to passkeys', 'Rate limits per customer', 'Load test the new sign-in', 'Faster first sign-in']);
    expect(orchard.piecesTotal).toBe(4);
    expect(orchard.tasks.tasks).toHaveLength(2);
    expect(mergeWork([host<WorkResult>(null, { error: 'gone' })])).toBeNull();
    // A computer has one name on the page: the window's, not the one its answer came with.
    expect([...new Set(orchard.pieces.flatMap((p) => p.onHosts.map((h) => h.hostLabel)))].sort()).toEqual(['This PC', 'cellar']);
  });
});

describe('a source that is not there', () => {
  it('is one line, and an old one keeps what it had', () => {
    expect(missingSource({ state: 'not-github', text: null, readAt: null }, 'GitHub', NOW)).toBe('This project is not on GitHub.');
    expect(missingSource({ state: null, text: null, readAt: null }, 'GitHub', NOW)).toBe('GitHub is being read.');
    expect(missingSource({ state: 'ok', text: null, readAt: NOW }, 'GitHub', NOW)).toBeNull();
    expect(missingSource({ state: 'error', text: 'GitHub was not reached', readAt: NOW - HOUR }, 'GitHub', NOW)).toBeNull();
    expect(readNote({ state: 'error', text: 'GitHub was not reached', readAt: NOW - HOUR }, NOW)).toBe('As read 1 h ago. GitHub was not reached');
    expect(readNote({ state: 'ok', text: null, readAt: NOW - MIN }, NOW)).toBeNull();
  });
});

describe('a source that is held back', () => {
  const held = { state: 'rate-limited', text: 'Read less often for now.', readAt: NOW - 3 * HOUR, resumesAt: NOW + 50 * MIN };
  it('keeps what was read with its age, and says when it is read again', () => {
    expect(readNote({ ...held, text: 'Read less often for now' }, NOW)).toBe('As read 3 h ago. Read less often for now, it is read again from 16:10');
    expect(missingSource(held, 'GitHub', NOW)).toBeNull();
    expect(missingSource({ ...held, readAt: null }, 'GitHub', NOW)).toBe('Read less often for now, it is read again from 16:10.');
    expect(missingSource({ ...held, readAt: null, resumesAt: NOW - MIN }, 'GitHub', NOW)).toBe('Read less often for now.');
  });
});

describe('the next step', () => {
  const o = mergeOverviews(s.overview)!;
  const line = backlogOf(backlogLines(s.backlog), ORCHARD, NOW);
  it('is the user\'s, else an agent\'s, else the line\'s, in the daemon\'s order', () => {
    expect(nextStep(o.needsYou, o.forAgents, orchard.pieces, line)).toMatchObject({ lead: 'You', what: 'Keep password sign-in for old accounts?' });
    expect(nextStep([], o.forAgents, orchard.pieces, line)).toMatchObject({ lead: 'An agent', what: 'Faster first sign-in' });
    expect(nextStep([], [], orchard.pieces, line)).toMatchObject({ lead: 'Next in line', what: 'Load test the new sign-in' });
    expect(nextStep([], [], orchard.pieces, [])).toMatchObject({ lead: 'Nobody is on this', what: 'Faster first sign-in' });
    expect(nextStep([], [], [], [])).toBeNull();
  });
});

describe('a pull request', () => {
  it('says its checks by name, its review, its conflicts and its place in the merge queue', () => {
    const say = (i: number) => pullRequestWords(tidepool.github.pullRequests[i], NOW).map((x) => x.text);
    expect(say(0)).toEqual(['Draft', 'No checks']);
    expect(say(1)).toEqual(['2 checks failed: unit tests and browser tests', 'needs a review']);
    expect(say(2)).toEqual(['8 checks passed', 'approved', 'place 2 in the merge queue, GitHub expects 40 min']);
    expect(pullRequestWords(orchard.github.pullRequests[1], NOW).map((x) => x.text)).toContain('has conflicts');
  });
  it('does not list every name', () => {
    expect(checksWords({ ...NO_CHECKS, state: 'failed', failed: 5, failedNames: ['a', 'b', 'c', 'd', 'e'] }).text).toBe('5 checks failed: a, b, c and 2 more');
    expect(checksWords(pullRequest(1, 'x', 'x').checks).text).toBe('2 checks running: unit tests and browser tests, 7 passed');
  });
});

describe('a pull request that stands still', () => {
  it('has nothing running and no time that GitHub expects', () => {
    const work = mergeWork(answers(scenes.standsStill(), TIDEPOOL))!;
    const say = (i: number) => { const p = work.github.pullRequests[i]; return pullRequestWords(p, NOW, standsStill(p.number, work.pieces)).map((x) => x.text); };
    expect(say(2)).toEqual(['8 checks passed', 'approved', 'place 2 in the merge queue, which stands still']);
    expect(say(1)).toEqual(['2 checks failed: unit tests and browser tests', 'needs a review']);
    expect(checksWords(pullRequest(1, 'x', 'x').checks, true).text).toBe('2 checks stand still: unit tests and browser tests, 7 passed');
    expect(standsStill(91, tidepool.pieces)).toBe(false);
  });
});

describe('a pull request read in brief', () => {
  it('has the number of its checks and no empty list of names', () => {
    const work = mergeWork(answers(scenes.cutShort(), ORCHARD))!;
    const inBrief = work.github.pullRequests.find((p) => p.brief)!;
    expect(pullRequestWords(inBrief, NOW).map((x) => x.text)).toEqual(['2 checks failed', 'read up to 10 min before the others']);
    // Its own time, where its daemon says it.
    expect(pullRequestWords(work.github.pullRequests.find((p) => p.number === 8)!, NOW).at(-1)!.text).toBe('read 8 min ago');
    expect(work.terminalsNotPlaced).toBe(1);
  });
});

describe('issues and tasks', () => {
  it('names the piece that is on it', () => {
    expect(issueWords(orchard.github.issues[0], orchard.pieces, NOW)).toEqual({ text: 'Worked on in "Rate limits per customer", Spring release 13 Mar', tone: 'quiet' });
    expect(issueWords(orchard.github.issues[1], orchard.pieces, NOW).text).toBe('No piece of work for it yet, assigned to theo');
    expect(issueWords({ ...orchard.github.issues[0], dueAt: NOW - HOUR }, [], NOW).tone).toBe('trouble');
    expect(taskWords(task('t', 'T', { status: 'blocked', priority: 'high' }), [])).toEqual({ text: 'Blocked, high priority', tone: 'trouble' });
  });
});

describe('what runs and what is in line', () => {
  it('takes the runs that name the project, or that its own terminal started', () => {
    const list = mergeMachines(s.machines);
    expect(runsOf(list, 'orchard-api', new Set()).map((r) => r.run.id)).toEqual(['r-1']);
    expect(runsOf([{ ...list[0], runs: [run('x', 'X', { terminal: { host: null, processId: 't-1', name: null } })] }], 'other', new Set(['t-1']))).toHaveLength(1);
    expect(runWords({ run: run('x', 'X'), machine: 'cellar' }, NOW)).toBe('On cellar, running for 20 min, likely done 15:45');
    expect(runWords({ run: run('x', 'X', { state: 'waiting', place: 3, waitingOn: 'cores', expectedStartAt: null }), machine: 'cellar' }, NOW)).toBe('On cellar, place 3 in line, waiting: cores, start not known');
  });
  it('takes the project\'s own items of each host\'s line', () => {
    const items = backlogOf(backlogLines(s.backlog), ORCHARD, NOW);
    expect(items.map((i) => i.item.title)).toEqual(['Passkey sign-in', 'Load test the new sign-in', 'Getting started guide']);
    expect(items.map((i) => placeWords(i, true))).toEqual(['Running, claude, on this PC', 'Place 1 in line, claude, on this PC', 'Place 3 in line, gemini, on this PC']);
    expect(backlogOf([{ hostKey: SECOND, hostLabel: 'cellar', plan: { ...s.backlog[0].result!, items: [planned('a', 'A', { project: 'repo:/x' })] } }], 'repo:/x', NOW)).toEqual([]);
  });
});

describe('checks and terminals', () => {
  it('gives each run a bar, and says what the last one came to', () => {
    const t = trendWords({ kind: 'test', tool: 'vitest', runs: 3, passedRuns: 2, failedRuns: 1, medianDurationMs: 12_000, direction: 'worsening', outcomes: ['passed', 'passed', 'failed'], durationsMs: [10_000, null, 40_000] });
    expect(t).toMatchObject({ name: 'Test, vitest', text: '2 of 3 runs passed, half of them within 12 s', label: 'Last 3 runs, 1 found problems', last: { text: 'The last run found problems', tone: 'trouble' }, direction: 'getting worse' });
    expect(t.bars.map((b) => b.height)).toEqual([25, 20, 100]);
  });
  it('tells the same check of two hosts apart', () => {
    const t = { kind: 'test', tool: 'vitest', runs: 1, passedRuns: 1, failedRuns: 0, medianDurationMs: null, direction: 'unknown' as const, outcomes: ['passed' as const], durationsMs: [null] };
    const two = checksHere([{ ...t, hostKey: LOCAL, hostLabel: 'this computer' }, { ...t, hostKey: SECOND, hostLabel: 'cellar' }], true);
    expect(two.map((x) => x.text)).toEqual(['1 of 1 run passed, on this PC', '1 of 1 run passed, on cellar']);
    expect(new Set(two.map((x) => x.id)).size).toBe(2);
    expect(checksHere([{ ...t, hostKey: LOCAL, hostLabel: 'this computer' }], false)[0].text).toBe('1 of 1 run passed');
  });
  it('lists who waits for the user first, from the pieces where the window has no more', () => {
    expect(terminalsHere(null, orchard.pieces, NOW, false).map((t) => [t.name, t.state.text])).toEqual([['auth', 'Needs you'], ['limits', 'Working'], ['load', 'Working']]);
    // One piece on two hosts, with a terminal on each.
    expect(terminalsHere(null, orchard.pieces, NOW, true).map((t) => t.what.split(', ').at(-1))).toEqual(['on this PC', 'on this PC', 'on cellar']);
    const view = { terminals: [
      { processId: 'sh', name: 'shell', agent: null, state: 'idle', stateSinceMs: null, branch: 'main', hostKey: LOCAL, hostLabel: 'this computer' },
      { processId: 't-auth', name: 'auth', agent: 'claude', state: 'needs-input', stateSinceMs: NOW - 5 * MIN, branch: 'x', hostKey: LOCAL, hostLabel: 'this computer' }
    ] } as unknown as ProjectView;
    expect(terminalsHere(view, orchard.pieces, NOW, true)).toEqual([
      { processId: 't-auth', name: 'auth', what: 'Move sign-in to passkeys, claude, on this PC', state: { text: 'Needs you, 5 min', tone: 'need' } },
      { processId: 'sh', name: 'shell', what: 'main, terminal, on this PC', state: { text: 'Idle', tone: 'quiet' } }
    ]);
  });
  it('says how long a finished one took', () => {
    expect(mergedWords(orchard.github.merged[0], NOW)).toBe('#35, merged 20 h ago, took 6 h');
  });
});

describe('what belongs to a piece', () => {
  it('says how that is known, and what is missing and why', () => {
    expect(proofWords('pull-request')).toBe('its pull request closes it');
    expect(proofWords('something-new')).toBe('how this is known is not said');
    const at = (key: string) => projects.find((p) => p.key === windowKeyOf(key, LOCAL))!;
    expect(missingLinks(orchard.pieces[1], at(ORCHARD)).map((m) => [m.name, m.text])).toEqual([['Task', 'No task tracker is connected on this host'], ['Backlog', 'Not from the backlog']]);
    expect(missingLinks(at(PAPERKITE).pieces[0], at(PAPERKITE)).find((m) => m.name === 'Pull request')?.text).toBe('This project has no GitHub repository');
  });
});

describe('what the summary counts', () => {
  const none: ProjectCounts = {
    terminals: 0, agents: 0, agentsWorking: 0, agentsNeedsInput: 0, agentsIdle: 0, agentsUnknown: 0, unreadNotices: 0,
    operationsRunning: 0, operationsDone: 0, operationsFailed: 0, operationsCancelled: 0, checksRunning: 0, operationsWithFindings: 0
  };

  it('leaves out what is 0, and what waits or is over', () => {
    expect(countLines({ ...none, agentsNeedsInput: 2, operationsDone: 4, operationsCancelled: 1 })).toEqual([]);
    expect(agentCounts({ ...none, agents: 2, agentsNeedsInput: 2 })).toBeNull();
  });

  it('keeps checks and operations apart', () => {
    expect(countLines({ ...none, checksRunning: 2, operationsRunning: 1, operationsFailed: 2 }).map((l) => [l.id, l.text]))
      .toEqual([['checks', '2 checks running'], ['operations', '1 operation running'], ['failed', '2 operations failed']]);
  });

  it('says which agents work, which are idle, and which are not known', () => {
    expect(agentCounts({ ...none, agentsWorking: 1, agentsIdle: 2, agentsUnknown: 1 })).toBe('Agents: 1 working, 2 idle, 1 in a state that is not known');
  });

  it('says the times of an agent, and that they are not measured rather than 0', () => {
    const t = { workingMs: 65 * MIN, needsInputMs: 20_000, idleMs: 0, lastNeedsInputAtMs: NOW - 3 * MIN };
    expect(agentTimes(t, NOW)).toBe('Worked 1 h 5 min, waited for you less than a minute, last asked 3 min ago');
    expect(agentTimes({ ...t, needsInputMs: 0, lastNeedsInputAtMs: null }, NOW)).toBe('Worked 1 h 5 min, has not waited for you');
    expect(agentTimes({ ...t, workingMs: 0, needsInputMs: 0, lastNeedsInputAtMs: null }, NOW)).toBe('Its times are not measured yet');
  });

  it('counts a check as failed by its last run only', () => {
    const trend = (...outcomes: string[]) => ({ outcomes }) as unknown as ProjectView['checks']['trends'][number];
    expect(failingChecks({ checks: { recent: [], flaky: [], trends: [trend('failed', 'passed'), trend('passed', 'failed'), trend()] } })).toBe(1);
  });
});
