import { describe, it, expect } from 'vitest';
import { buildProjects, folderKeyOf, isEmptyPinned, projectKeyOf, windowKeyOf, type ProjectMember } from './rail-projects';
import type { RunLine } from './project-runs';
import type { RegistryProject } from '$lib/stores/project-registry.svelte';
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

  it('no identity yet is Unknown repository, never a guess; a terminal in no repository is not a project', () => {
    const v = buildProjects([m('a', undefined, 'devbox', '/w/x'), m('b', { state: 'error' }), m('c', { state: 'none' }, null, '/work/notes')]);
    expect(v.unknown.map((g) => g.members.map((x) => x.node.key))).toEqual([['b'], ['a']]);
    expect(v.projects).toEqual([]);
    expect(v.other.map((x) => x.node.key)).toEqual(['c']);
  });

  it('raw terminals (home, /work, no path) all land in the one Other terminals list, never as project rows', () => {
    const v = buildProjects([
      m('home', { state: 'none' }, null, '/home/u'),
      m('tmp', { state: 'none' }, 'devbox', '/work'),
      m('nopath', { state: 'none' }, null, null),
      m('app', repo({ originUrl: 'x.com/o/app', root: '/w/app' }))
    ]);
    expect(v.projects.map((p) => p.name)).toEqual(['app']);
    expect(v.other.map((x) => x.node.key).sort()).toEqual(['home', 'nopath', 'tmp']);
  });

  it('a PINNED folder stays a project: by a window pin or by its registry entry, with or without terminals in it', () => {
    const regEntry = (key: string, name: string, folder: string, pinned: boolean): RegistryProject => ({
      offered: true,
      key, daemonKey: key, hostKey: 'devbox', kind: 'folder', name, folder,
      checkouts: [{ root: folder, lastActive: '2026-11-01' }], firstSeen: '2026-11-01', lastActive: '2026-11-01', pinned
    });
    const v = buildProjects(
      [m('a', { state: 'none' }, 'devbox', '/srv/app'), m('b', { state: 'none' }, 'devbox', '/srv/notes/')],
      [{ projectKey: folderKeyOf('devbox', '/srv/notes'), name: 'notes', hostKey: 'devbox', hostLabel: 'devbox', path: '/srv/notes', verified: true }],
      [regEntry('folder:devbox|/srv/app', 'app', '/srv/app', true), regEntry('folder:devbox|/srv/empty', 'empty', '/srv/empty', true),
        regEntry('folder:devbox|/srv/scratch', 'scratch', '/srv/scratch', false)]
    );
    expect(v.projects.map((p) => [p.key, p.kind, p.pinned, p.checkouts.length])).toEqual([
      ['folder:devbox|/srv/app', 'folder', true, 1],
      ['folder:devbox|/srv/empty', 'folder', true, 0],
      ['folder:devbox|/srv/notes', 'folder', true, 1]
    ]);
    expect(v.other).toEqual([]);
    // An unpinned folder the host recorded is where a raw terminal was: not a Recent project either.
    expect(v.recent).toEqual([]);
    // Unless work waits for it.
    const scratch = regEntry('folder:devbox|/srv/scratch', 'scratch', '/srv/scratch', false);
    expect(buildProjects([], [], [scratch], [], 0, new Set([scratch.key])).recent.map((r) => r.name)).toEqual(['scratch']);
  });

  it('a pinned folder project is single-system: the same path on two hosts is two projects', () => {
    const pin = (host: string) => ({ projectKey: folderKeyOf(host, '/srv/app'), name: 'app', hostKey: host, hostLabel: host, path: '/srv/app', verified: true });
    const v = buildProjects([
      m('a', { state: 'none' }, 'devbox', '/srv/app'),
      m('b', { state: 'none' }, 'staging', '/srv/app/'),
      m('c', { state: 'none' }, 'devbox', '/srv/app')
    ], [pin('devbox'), pin('staging')]);
    expect(v.projects.map((p) => p.key)).toEqual(['folder:devbox|/srv/app', 'folder:staging|/srv/app']);
    expect(v.projects[0].checkouts[0].members).toHaveLength(2);
    expect(folderKeyOf(null, '/x/')).toBe('folder:local|/x');
  });

  it('registry: open projects learn their entries; pinned-and-closed is empty pinned; the rest are Recent by last activity', () => {
    const entry = (key: string, name: string, lastActive: string, pinned = false, hostKey = 'local'): RegistryProject => ({
      offered: true,
      key, daemonKey: key, hostKey, kind: key.startsWith('folder:') ? 'folder' : 'git', name,
      checkouts: [{ root: `/w/${name}`, lastActive }], firstSeen: lastActive, lastActive, pinned
    });
    const v = buildProjects(
      [m('a', repo({ originUrl: 'github.com/acme/open', root: '/w/open' }))],
      [],
      [
        entry('origin:github.com/acme/open', 'open', '2026-11-01'),
        entry('origin:github.com/acme/pinned', 'pinned', '2026-10-01', true, 'u@devbox:22'),
        entry('local:local|/w/old', 'old', '2026-09-01'),
        entry('origin:github.com/acme/new', 'new', '2026-11-02'),
        entry('origin:github.com/acme/new', 'new', '2026-11-03', false, 'u@build:22')
      ]
    );
    expect(v.projects.map((p) => [p.name, p.pinned, p.registry.length])).toEqual([['pinned', true, 1], ['open', false, 1]]);
    expect(isEmptyPinned(v.projects[0])).toBe(true);
    expect(v.projects[0].pin).toMatchObject({ hostKey: 'u@devbox:22', path: '/w/pinned', verified: true });
    expect(v.recent.map((r) => [r.name, r.lastActive, r.registry.map((e) => e.hostKey)])).toEqual([
      ['new', '2026-11-03', ['u@build:22', 'local']],
      ['old', '2026-09-01', ['local']]
    ]);
    expect(windowKeyOf('repo:/w/x', 'h')).toBe('local:h|/w/x');
    expect(windowKeyOf('folder:/w/x', 'h')).toBe('folder:h|/w/x');
    expect(windowKeyOf('origin:github.com/a/b', 'h')).toBe('origin:github.com/a/b');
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

  describe('runs as info lines (§6.6)', () => {
    const now = Date.parse('2026-12-06T12:00:00Z');
    const run = (id: string, over: Partial<RunLine>): RunLine => ({
      id, source: 'check', kind: 'test', name: 'vitest', state: 'passed', detail: '10 passed',
      startedAt: now - 60_000, endedAt: now - 30_000, openLabel: 'Open', openHint: 'opens it', open: () => {}, ...over
    });

    it('a run goes to the project its path resolved to; a run naming only its repository to the one project of that name', () => {
      const v = buildProjects(
        [m('a', repo({ originUrl: 'github.com/acme/app', root: '/w/app' })), m('b', repo({ originUrl: 'github.com/acme/docs', root: '/w/docs' }))],
        [], [],
        [
          run('c1', { projectKey: 'origin:github.com/acme/app' }),
          run('f1', { source: 'remote', kind: 'build', name: 'tman build', state: 'running', repoName: 'Docs' })
        ],
        now
      );
      const byName = Object.fromEntries(v.projects.map((p) => [p.name, p.runs.map((r) => r.id)]));
      expect(byName).toEqual({ app: ['c1'], docs: ['f1'] });
    });

    it('a run whose project is not listed, or whose name two projects share, is shown nowhere', () => {
      const v = buildProjects(
        [m('a', repo({ originUrl: 'github.com/acme/web', root: '/a' })), m('b', repo({ originUrl: 'github.com/jdoe/web', root: '/b' }))],
        [], [],
        [run('f1', { source: 'remote', repoName: 'web' }), run('c1', { projectKey: 'origin:github.com/acme/other' })],
        now
      );
      expect(v.projects.flatMap((p) => p.runs)).toEqual([]);
    });

    it('a raw terminal\'s run (a folder that is not pinned) has no project row to go under', () => {
      const v = buildProjects([m('a', { state: 'none' }, null, '/work')], [], [], [run('c1', { projectKey: folderKeyOf(null, '/work') })], now);
      expect(v.projects).toEqual([]);
    });

    it('an empty pinned project still shows its runs', () => {
      const v = buildProjects([], [{ projectKey: 'origin:x.com/o/zeta', name: 'zeta', hostKey: null, hostLabel: null, path: '/z', verified: true }],
        [], [run('c1', { projectKey: 'origin:x.com/o/zeta', state: 'failed', detail: '2 failed' })], now);
      expect(isEmptyPinned(v.projects[0])).toBe(true);
      expect(v.projects[0].runs.map((r) => r.id)).toEqual(['c1']);
    });
  });
});

describe('one rule for what a project is', () => {
  // The lens groups terminals by projectKeyOf; the project view (dock lines, panel) merges each host's
  // project.summary by windowKeyOf. Both now take the daemon's key, so a project row opens ITS panel.
  it("takes the daemon's projectKey, qualified for the host exactly as the project view qualifies it", () => {
    const origin = { state: 'repo', root: '/w/app', mainRoot: '/w/app', originUrl: 'github.com/Acme/App', projectKey: 'origin:github.com/acme/app' } as const;
    expect(projectKeyOf(origin, 'u@buildhost2:22')).toBe(windowKeyOf('origin:github.com/acme/app', 'u@buildhost2:22'));
    const local = { state: 'repo', root: '/w/wt', mainRoot: '/w/main', projectKey: 'repo:/w/main' } as const;
    expect(projectKeyOf(local, 'u@buildhost2:22')).toBe(windowKeyOf('repo:/w/main', 'u@buildhost2:22'));
    expect(projectKeyOf(local, null)).toBe(windowKeyOf('repo:/w/main', 'local'));
  });

  it('an identity from an older daemon (no projectKey) still keys the same way', () => {
    expect(projectKeyOf({ state: 'repo', root: '/w/app', originUrl: 'github.com/Acme/App' }, null)).toBe('origin:github.com/acme/app');
    expect(projectKeyOf({ state: 'repo', root: '/w/wt', mainRoot: '/w/main' }, 'h')).toBe(windowKeyOf('repo:/w/main', 'h'));
  });
});

describe('a terminal is filed under its own project, not its parent shell\'s', () => {
  // A shell tab whose directory is one project, and `claude` typed at its prompt working in another repository.
  const shellNode = (over: Record<string, unknown> = {}) =>
    ({ key: 'process:sh', kind: 'process', processId: 'sh', tile: false, status: 'quiet', title: 'devbox', ...over } as unknown as RailNode);
  const termNode = (key: string, owner = 'sh') =>
    ({ key, kind: 'terminal', ownerProcessId: owner, pty: true, status: 'working', title: 'fix the deploy' } as unknown as RailNode);
  const site = repo({ originUrl: 'github.com/acme/site', root: '/home/u/client/site', branch: 'main', projectKey: 'origin:github.com/acme/site' });
  // The daemon's place for the agent: project key, name and branch, no path.
  const tool = repo({ projectKey: 'origin:github.com/acme/tool', originUrl: 'github.com/acme/tool', branch: 'fix/deploy' });
  const shell = (over?: Record<string, unknown>): ProjectMember =>
    ({ node: shellNode(over), hostKey: 'devbox', hostLabel: null, path: '/home/u/client/site', repo: site, desktopName: 'site' });
  const agent = (key = 'terminal:a'): ProjectMember =>
    ({ node: termNode(key), hostKey: 'devbox', hostLabel: null, path: null, repo: tool, desktopName: 'site', projectName: 'tool' });

  // The shell (the CLI wrapper) and the terminal started at its prompt are two identities: each is a row under its
  // own project. The wrapper's row used to be hidden when it only hosted an agent (`hostOnlyShells`), with the agent
  // carrying its host — which lost the wrapper from the tree.
  it('an agent typed in a shell of another project is listed under the agent\'s project, and the shell under its own', () => {
    const v = buildProjects([shell(), agent()]);
    expect(v.projects.map((p) => p.name)).toEqual(['site', 'tool']);
    expect(v.projects[0].checkouts[0].members.map((x) => x.node.key)).toEqual(['process:sh']);
    const [toolCheckout] = v.projects[1].checkouts;
    expect(toolCheckout.branch).toBe('fix/deploy');
    expect(toolCheckout.members.map((x) => x.node.key)).toEqual(['terminal:a']);
    expect(v.other).toEqual([]);
    expect(v.unknown).toEqual([]);
  });

  it('the shell keeps its row whatever runs at its prompt, quiet or not', () => {
    const plain: ProjectMember = { ...agent('terminal:b'), repo: site, projectName: undefined, path: '/home/u/client/site' };
    for (const over of [{}, { status: 'needs' }, { status: 'working' }]) {
      const v = buildProjects([shell(over), agent(), plain]);
      expect(v.projects.map((p) => p.name)).toEqual(['site', 'tool']);
      expect(v.projects[0].checkouts[0].members.map((x) => x.node.key)).toEqual(['process:sh', 'terminal:b']);
      expect(v.projects[1].checkouts[0].members.map((x) => x.node.key)).toEqual(['terminal:a']);
    }
  });

  it('a binding the daemon gave without a root joins the checkout of its host and branch: no extra level', () => {
    const tab: ProjectMember = {
      node: shellNode({ key: 'process:t2', processId: 't2' }), hostKey: 'devbox', hostLabel: null, path: '/w/tool',
      repo: repo({ projectKey: 'origin:github.com/acme/tool', originUrl: 'github.com/acme/tool', root: '/w/tool', branch: 'fix/deploy' }), desktopName: 'tool'
    };
    const v = buildProjects([agent(), shell(), tab]);
    const p = v.projects.find((x) => x.name === 'tool')!;
    expect(p.checkouts).toHaveLength(1);
    expect(p.checkouts[0].root).toBe('/w/tool');
    expect(p.checkouts[0].members.map((x) => x.node.key).sort()).toEqual(['process:t2', 'terminal:a']);
  });

  it("names the project by the daemon's name when nothing else in the window describes it", () => {
    const v = buildProjects([{ ...agent(), repo: repo({ projectKey: 'repo:/w/notes-repo', mainRoot: '/w/notes-repo' }), projectName: 'Notes' }]);
    expect(v.projects.map((p) => [p.name, p.checkouts[0].root])).toEqual([['Notes', '/w/notes-repo']]);
  });
});
