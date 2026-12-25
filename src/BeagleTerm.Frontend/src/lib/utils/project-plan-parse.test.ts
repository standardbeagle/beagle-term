import { describe, expect, it } from 'vitest';
import { answerPlan, asSent, LOADTEST, PASSKEYS, scenes, UNDO, type SceneName } from '$lib/components/plan/plan-fixtures';
import { parseAccounts, parseBacklogPlan, parseHosts, parseMachines, parseOverview, parseUndo, parseWork } from './project-plan-parse';

const junk = [undefined, null, 7, 'x', [], { hosts: 'no' }, { hosts: [null, 3, {}, { hostKey: 4 }] }];

describe('the planning answers, parsed', () => {
  it.each(Object.keys(scenes) as SceneName[])('gives back every field of the %s scene, with null for what was left out', (name) => {
    const s = scenes[name]();
    expect(parseHosts(answerPlan(s, 'plan:overview'), parseOverview).map((h) => h.result && { ...h.result })).toEqual(
      s.overview.map((h) => h.result && { ...h.result }));
    expect(parseHosts(answerPlan(s, 'plan:machines'), parseMachines)).toEqual(s.machines);
    expect(parseHosts(answerPlan(s, 'plan:accounts'), parseAccounts)).toEqual(s.accounts);
    expect(parseHosts(answerPlan(s, 'plan:backlog'), parseBacklogPlan)).toEqual(s.backlog);
    for (const [at, work] of Object.entries(s.work)) {
      const [hostKey, project] = at.split(' ');
      expect(parseHosts(answerPlan(s, 'plan:work', { hostKey, project }), parseWork)[0].result).toEqual(work);
    }
  });

  it('holds nothing of an answer that is none', () => {
    for (const v of junk) expect(parseHosts(v, parseOverview)).toEqual([]);
    for (const parse of [parseOverview, parseWork, parseMachines, parseAccounts, parseBacklogPlan]) for (const v of junk) expect(() => parse(v)).not.toThrow();
  });

  it('says unknown where a figure is missing or is no number', () => {
    const o = parseOverview({ projects: [{ key: 'k', name: 'n', counts: { running: 'many', issues: null } }] });
    expect(o.projects[0].counts).toMatchObject({ running: 0, issues: null, pullRequests: null });
    expect(parseAccounts({ accounts: [{ id: 'a', leftPct: 'NaN' }] }).accounts[0]).toMatchObject({ state: 'unknown', leftPct: null });
  });

  it('takes what an older daemon does not say as not said', () => {
    const o = parseOverview({ projects: [{ key: 'k', name: 'n' }] });
    expect(o.projects[0]).toMatchObject({ counts: { atLeast: [] }, github: { resumesAt: null } });
    expect(o.attention).toMatchObject({ forAgentsAtLeast: false, terminalsNotPlaced: 0 });
    const w = parseWork({ github: { pullRequests: [{ number: 4 }] } });
    expect(w).toMatchObject({ terminalsNotPlaced: 0, github: { pullRequests: [{ brief: false, readAt: null }] } });
  });

  it('keeps when a pull request was read, where its daemon says it', () => {
    expect(parseWork({ github: { pullRequests: [{ number: 5, brief: true, readAt: 1_700_000_000_000 }] } }).github.pullRequests[0]).toMatchObject({ brief: true, readAt: 1_700_000_000_000 });
  });

  it('keeps the goal of a piece, the choice that a change of it must name, and what agents suggest', () => {
    const [load, passkeys] = [LOADTEST, PASSKEYS].map((p) => parseWork({ pieces: [asSent(p)] }).pieces[0]);
    expect(passkeys).toMatchObject({ goal: { title: 'Sign-in without passwords', dueOn: '2026-03-20' }, goalChoice: 'v-2', suggestions: [] });
    expect(load).toMatchObject({ goal: null, goalChoice: null, suggestions: [{ goalId: 'g-1', from: { processId: 't-auth', name: 'auth' } }] });
    // A choice stays where its goal is not here: an older daemon's silence is no choice.
    expect(parseWork({ pieces: [{ id: 'branch:x', goalChoice: 'v-9' }, { id: 'branch:y' }] }).pieces.map((p) => [p.goal, p.goalChoice])).toEqual([[null, 'v-9'], [null, null]]);
  });

  it('opens web pages only', () => {
    const o = parseOverview({ projects: [{ key: 'k', name: 'n', url: 'javascript:alert(1)' }], attention: { needsYou: [{ kind: 'question', title: 't', url: 'file:///etc' }] } });
    expect(o.projects[0].url).toBeNull();
    expect(o.attention.needsYou[0].url).toBeNull();
  });

  it('keeps a word it does not know, and counts at least what it lists', () => {
    const o = parseOverview({ projectsTotal: 0, projects: [{ key: 'k', name: 'n', pieces: [{ id: 'branch:x', stage: { at: 'review', state: 'dreaming' } }] }] });
    expect(o.projectsTotal).toBe(1);
    expect(o.projects[0].pieces[0].stage).toMatchObject({ at: 'review', state: 'dreaming', done: [], since: null });
  });

  it('takes an undo whole or not at all', () => {
    expect(parseUndo(UNDO)).toEqual(UNDO);
    expect(parseUndo({ ...UNDO, from: null })).toBeNull();
    expect(parseUndo(undefined)).toBeNull();
  });
});
