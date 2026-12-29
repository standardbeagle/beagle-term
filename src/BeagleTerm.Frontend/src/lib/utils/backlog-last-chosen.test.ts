import { describe, it, expect } from 'vitest';
import { ANY_HOST, lastChosen, parseBacklogChoices, parseBacklogHostState } from './backlog';

const T = (h: number) => `2026-12-08T${String(h).padStart(2, '0')}:00:00Z`;
const choices = (projects: Array<[string, string, string, number]>, host?: string) =>
  parseBacklogChoices({ projects: projects.map(([project, agent, priority, h]) => ({ project, agent, priority, at: T(h) })), host: host ? { host, at: T(9) } : null })!;

describe('what an Add form opens with', () => {
  it('is the host this computer last added to, with that host\'s latest project, agent and priority', () => {
    const hosts = [
      { hostKey: 'local', choices: choices([['a', 'claude', 'low', 9]], 'far') },
      { hostKey: 'far', choices: choices([['b', 'claude', 'normal', 1], ['c', 'agy', 'high', 2]]) }
    ];
    expect(lastChosen(hosts)).toEqual({ hostKey: 'far', project: 'c', agent: 'agy', priority: 'high' });
    expect(lastChosen(hosts, { hostKey: 'far', project: 'b' })).toMatchObject({ project: 'b', agent: 'claude', priority: 'normal' });
  });

  it('passes over a project its host no longer offers, unless the form was opened for it', () => {
    const hosts = [{ hostKey: 'local', choices: choices([['a', 'claude', 'low', 1], ['b', 'agy', 'high', 9]]) }];
    const gone = (hostKey: string, project: string) => hostKey === 'local' && project === 'b';
    expect(lastChosen(hosts)).toMatchObject({ project: 'b' });
    expect(lastChosen(hosts, {}, gone)).toMatchObject({ project: 'a', agent: 'claude', priority: 'low' });
    expect(lastChosen(hosts, { hostKey: 'local', project: 'b' }, gone)).toMatchObject({ project: 'b', agent: 'agy' });
  });

  it('keeps the last host when it is away, with no project chosen', () => {
    expect(lastChosen([{ hostKey: 'local', choices: choices([['a', 'agy', 'low', 9]], 'far') }])).toMatchObject({ hostKey: 'far', project: '' });
  });

  it('without a remembered host takes the one with the latest choice, and with nothing remembered the first', () => {
    expect(lastChosen([{ hostKey: 'local' }, { hostKey: 'far', choices: choices([['b', 'agy', 'urgent', 1]]) }]).hostKey).toBe('far');
    expect(lastChosen([{ hostKey: 'far' }])).toEqual({ hostKey: 'far', project: '', agent: 'claude', priority: 'normal' });
    expect(lastChosen([]).hostKey).toBe('local');
  });

  it('without a host takes the project last chosen on any of them, and that project\'s own priority', () => {
    const hosts = [
      { hostKey: 'local', choices: choices([['a', 'claude', 'low', 9]], 'far') },
      { hostKey: 'far', choices: choices([['a', 'agy', 'high', 2], ['b', 'claude', 'urgent', 10]]) }
    ];
    expect(lastChosen(hosts, { hostKey: ANY_HOST })).toMatchObject({ hostKey: ANY_HOST, project: 'b', priority: 'urgent' });
    expect(lastChosen(hosts, { hostKey: ANY_HOST, project: 'a' })).toMatchObject({ project: 'a', priority: 'low' });
    expect(lastChosen(hosts, { hostKey: ANY_HOST }, (h, p) => h === 'far' && p === 'b')).toMatchObject({ project: 'a' });
  });

  it('keeps a choice that left the agent open', () => {
    expect(parseBacklogChoices({ projects: [{ project: 'a', agent: null, priority: 'low', at: T(1) }, { project: 'b', priority: 'high', at: T(2) }] })!.projects)
      .toMatchObject([{ project: 'b', agent: null }, { project: 'a', agent: null }]);
  });

  it('leaves out a choice it does not understand, and keeps the last state when a push has none', () => {
    const c = parseBacklogChoices({ projects: [{ project: 'a', agent: 'other', priority: 'low' }, null, { agent: 'agy' }] })!;
    expect(c).toEqual({ projects: [], host: null });
    const prior = parseBacklogHostState({ choices: { projects: [{ project: 'a', agent: 'agy', priority: 'low', at: T(1) }] } });
    expect(parseBacklogHostState({ running: 1 }, prior).choices!.projects).toHaveLength(1);
  });
});
