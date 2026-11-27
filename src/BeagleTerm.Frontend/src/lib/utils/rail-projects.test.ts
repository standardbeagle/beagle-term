import { describe, it, expect } from 'vitest';
import { buildProjects, isEmptyPinned, projectKeyOf, type ProjectMember } from './rail-projects';
import type { RailNode } from './rail-nodes';
import type { RepoIdentity } from '$lib/types';

const node = (key: string): RailNode => ({ key, kind: 'process' } as unknown as RailNode);

function m(key: string, repo: RepoIdentity | undefined, host: string | null = null, path: string | null = '/w'): ProjectMember {
  return { node: node(key), hostKey: host, hostLabel: host, path, repo, desktopName: 'D' };
}

const repo = (r: Partial<RepoIdentity>): RepoIdentity => ({ state: 'repo', ...r });

describe('buildProjects (spec v11 §6)', () => {
  it('groups by normalised origin: one repository on two hosts is one project with two checkouts', () => {
    const v = buildProjects([
      m('a', repo({ originUrl: 'github.com/acme/store', root: '/w/store', branch: 'main' }), 'devbox'),
      m('b', repo({ originUrl: 'github.com/Acme/Store', root: '/home/u/store', branch: 'main' }), 'staging')
    ]);
    expect(v.projects).toHaveLength(1);
    expect(v.projects[0].name).toBe('store');
    expect(v.projects[0].checkouts.map((c) => c.hostLabel)).toEqual(['devbox', 'staging']);
    expect(v.projects[0].checkouts.every((c) => !c.showPath)).toBe(true);
  });

  it('without an origin keys by host + main root, so linked worktrees join their main checkout', () => {
    const v = buildProjects([
      m('a', repo({ root: '/w/app', mainRoot: '/w/app', branch: 'main' })),
      m('b', repo({ root: '/w/app-feat', mainRoot: '/w/app', branch: 'feat', isLinkedWorktree: true }))
    ]);
    expect(v.projects).toHaveLength(1);
    expect(v.projects[0].name).toBe('app');
    expect(v.projects[0].checkouts).toHaveLength(2);
    expect(projectKeyOf(repo({ root: '/x' }), 'h')).toBe('local:h|/x');
  });

  it('no identity yet is Unknown repository, never a guess; state none is No repository', () => {
    const v = buildProjects([m('a', undefined, 'devbox', '/w/x'), m('b', { state: 'error' }), m('c', { state: 'none' }, null, '/tmp')]);
    expect(v.projects).toEqual([]);
    expect(v.unknown.map((g) => g.members.map((x) => x.node.key))).toEqual([['b'], ['a']]);
    expect(v.noRepo.map((g) => g.path)).toEqual(['/tmp']);
  });

  it('same name, different repository: the owner tells them apart', () => {
    const v = buildProjects([
      m('a', repo({ originUrl: 'github.com/acme/web', root: '/a' })),
      m('b', repo({ originUrl: 'github.com/jdoe/web', root: '/b' }))
    ]);
    expect(v.projects.map((p) => p.owner)).toEqual(['acme', 'jdoe']);
  });

  it('two checkouts on one host and branch each show their path', () => {
    const v = buildProjects([
      m('a', repo({ originUrl: 'x.com/o/s', root: '/w/s', branch: 'main' }), 'h'),
      m('b', repo({ originUrl: 'x.com/o/s', root: '/r/s', branch: 'main' }), 'h')
    ]);
    expect(v.projects[0].checkouts.map((c) => c.showPath)).toEqual([true, true]);
  });

  it('orders pinned first, then alphabetically; a pin with no members is an empty pinned project', () => {
    const v = buildProjects(
      [m('a', repo({ originUrl: 'x.com/o/beta', root: '/b' })), m('b', repo({ originUrl: 'x.com/o/Alpha', root: '/a' }))],
      [{ projectKey: 'origin:x.com/o/zeta', name: 'zeta', hostKey: 'h', hostLabel: 'h', path: '/z', verified: true }]
    );
    expect(v.projects.map((p) => p.name)).toEqual(['zeta', 'Alpha', 'beta']);
    expect(isEmptyPinned(v.projects[0])).toBe(true);
    expect(isEmptyPinned(v.projects[1])).toBe(false);
  });

  it('a pin on a live project marks it pinned and keeps its members', () => {
    const v = buildProjects([m('a', repo({ originUrl: 'x.com/o/s', root: '/s' }))], [
      { projectKey: 'origin:x.com/o/s', name: 's', hostKey: null, hostLabel: null, path: '/s', verified: true }
    ]);
    expect(v.projects).toHaveLength(1);
    expect(v.projects[0].pinned).toBe(true);
    expect(v.projects[0].checkouts[0].members).toHaveLength(1);
  });
});
