import { describe, it, expect } from 'vitest';
import {
  filterCandidates,
  filterResultAccessibleName,
  filterResults,
  filterTerms,
  markText,
  markedPieces,
  matchCountText,
  type FilterOpenDesktop,
  type FilterSources
} from './rail-filter';
import { EMPTY_AGGREGATE, type RailNode } from './rail-nodes';
import type { HostNote } from './connection-summary';

function node(key: string, over: Partial<RailNode> & { title: string }): RailNode {
  return {
    kind: 'process',
    key,
    desktopId: 'd1',
    hostKey: 'local',
    hostLabel: null,
    status: 'quiet',
    facts: {},
    project: { repoPath: null },
    activate: { to: 'process', desktopId: 'd1', processId: key },
    processId: key,
    tile: false,
    activityId: key,
    ...over
  } as RailNode;
}

function desktop(id: string, name: string, over: Partial<FilterOpenDesktop> = {}): FilterOpenDesktop {
  return { id, name, hosts: [], branch: null, aggregate: EMPTY_AGGREGATE, nodes: [], notes: [], ...over };
}

const unreachable: HostNote = {
  phrases: ['prod-db unreachable', 'sessions kept'],
  tone: 'err',
  acts: [{ act: 'reconnect', label: 'Reconnect' }, { act: 'diagnose', label: 'Diagnose…' }]
};

/** The mockup's figure: web on devbox with "vite dev" under it, nightly-build on devbox not open. */
function sources(): FilterSources {
  return {
    open: [
      desktop('d1', 'api-server', {
        branch: 'main',
        aggregate: { ...EMPTY_AGGREGATE, total: 3, needs: 1 },
        nodes: [
          node('p:pwsh', { title: 'pwsh', lastFailure: { exit: 1, reason: 'exit' } } as Partial<RailNode> & { title: string }),
          node('t:watch', { title: 'dotnet watch run', status: 'working', kind: 'terminal' } as Partial<RailNode> & { title: string }),
          node('a:claude', { title: 'fix the login redirect', status: 'needs', kind: 'agent', detail: 'Claude' } as Partial<RailNode> & { title: string })
        ]
      }),
      desktop('d2', 'web', {
        hosts: ['devbox'],
        nodes: [
          node('p:vite', { desktopId: 'd2', title: 'vite', detail: 'vite dev', status: 'working' } as Partial<RailNode> & { title: string }),
          node('p:sh', { desktopId: 'd2', title: 'pwsh' })
        ]
      }),
      desktop('d3', 'data-migration-q4', {
        hosts: ['prod-db'],
        notes: [{ rowKey: 'host:d3:u@prod-db:22', hostKey: 'u@prod-db:22', note: unreachable }],
        nodes: [node('p:psql', { desktopId: 'd3', title: 'psql migrate_q4.sql', status: 'disconnected' })]
      })
    ],
    hostGroups: [
      { key: 'u@devbox:22', label: 'devbox', stale: false, attachable: true, desktops: [{ id: 'h1', name: 'nightly-build', processCount: 3 }] }
    ],
    closed: [{ id: 'c1', name: 'scratch', processCount: 1, closeSummary: { live: { agent: 1 }, blocked: {} } }]
  };
}

const keys = (q: string) => filterResults(sources(), q)?.map((r) => r.key) ?? null;

describe('filterTerms', () => {
  it('splits on whitespace, lowercases, and is empty for a blank query', () => {
    expect(filterTerms('  Vite   DEV ')).toEqual(['vite', 'dev']);
    expect(filterTerms('   ')).toEqual([]);
  });
});

describe('markText', () => {
  it('marks every occurrence of every term, case-insensitively, merging overlaps', () => {
    expect(markText('Dev devbox', ['dev']).marks).toEqual([[0, 3], [4, 7]]);
    expect(markText('devbox', ['dev', 'evb']).marks).toEqual([[0, 4]]);
    expect(markText('nothing', ['dev']).marks).toEqual([]);
  });

  it('gives up the underline, never the text, when lowercasing changes the length', () => {
    expect(markText('İstanbul dev', ['dev'])).toEqual({ text: 'İstanbul dev', marks: [] });
  });

  it('splits into plain and matched pieces that rebuild the text', () => {
    const pieces = markedPieces(markText('on devbox', ['dev']));
    expect(pieces).toEqual([{ text: 'on ', hit: false }, { text: 'dev', hit: true }, { text: 'box', hit: false }]);
    expect(pieces.map((p) => p.text).join('')).toBe('on devbox');
  });
});

describe('filterResults', () => {
  it('is null for an empty query: nothing is filtered and the lens shows itself', () => {
    expect(filterResults(sources(), '')).toBeNull();
    expect(filterResults(sources(), '   ')).toBeNull();
  });

  it('the mockup figure: "dev" lists web (host devbox), vite dev (command) and nightly-build (on devbox), in that order', () => {
    expect(keys('dev')).toEqual(['filter:desktop:d2', 'filter:p:vite', 'filter:on:u@devbox:22:h1']);
    const [web, vite, nightly] = filterResults(sources(), 'dev')!;
    expect(web.meta[0]).toEqual({ text: 'devbox', marks: [[0, 3]] });
    expect(vite.crumb).toBe('web');
    expect(vite.meta.find((m) => m.text === 'vite dev')?.marks).toEqual([[5, 8]]);
    expect(nightly.meta.map((m) => m.text)).toEqual(['not open here', 'on devbox']);
    expect(nightly.meta[0].marks).toEqual([]);
    expect(nightly.meta[1].marks).toEqual([[3, 6]]);
  });

  it('matches a name, a command, a host, a branch and a state word', () => {
    expect(keys('api')).toEqual(['filter:desktop:d1']);
    expect(keys('watch run')).toEqual(['filter:t:watch']);
    expect(keys('prod-db')).toEqual(['filter:desktop:d3', 'filter:host:d3:u@prod-db:22']);
    expect(keys('main')).toEqual(['filter:desktop:d1']);
    expect(keys('needs you')).toEqual(['filter:desktop:d1', 'filter:a:claude']);
    expect(keys('working')).toEqual(['filter:t:watch', 'filter:p:vite']);
    expect(keys('failed')).toEqual(['filter:p:pwsh']);
    expect(keys('unreachable')).toEqual(['filter:host:d3:u@prod-db:22']);
    expect(keys('claude')).toEqual(['filter:a:claude']);
  });

  it('every term must match, each anywhere on the row', () => {
    expect(keys('pwsh failed')).toEqual(['filter:p:pwsh']);
    expect(keys('pwsh working')).toEqual([]);
  });

  it('reaches every child, not only the visible ones, and lists each with its desktop as a breadcrumb', () => {
    const r = filterResults(sources(), 'pwsh')!;
    expect(r.map((x) => [x.key, x.crumb])).toEqual([['filter:p:pwsh', 'api-server'], ['filter:p:sh', 'web']]);
    expect(r[0].status).toBe('quiet');
  });

  it('never searches the breadcrumb or "not open here": "web" lists the desktop, not its children', () => {
    expect(keys('web')).toEqual(['filter:desktop:d2']);
    expect(keys('not open')).toEqual([]);
  });

  it('lists a closed desktop by name and as "closed here", never by what was running when it closed', () => {
    expect(keys('scratch')).toEqual(['filter:closed:c1']);
    expect(keys('closed')).toEqual(['filter:closed:c1']);
    const [c] = filterResults(sources(), 'scratch')!;
    expect(c.meta.map((m) => m.text)).toEqual(['closed here', '1 agent was working']);
    expect(c.target).toEqual({ to: 'closed', desktopId: 'c1' });
  });

  it('nothing matches: an empty list, not null', () => {
    expect(filterResults(sources(), 'zzz')).toEqual([]);
  });

  it('a stale host\'s desktop is listed, says its host is not connected, and Enter reconnects', () => {
    const src = sources();
    src.hostGroups = [{ ...src.hostGroups[0], stale: true, attachable: false }];
    const [r] = filterResults(src, 'nightly')!;
    expect(r.meta.map((m) => m.text)).toEqual(['not open here', 'on devbox', 'devbox not connected']);
    expect(r.verb).toBe('reconnect');
    expect(r.target).toMatchObject({ to: 'host-desktop', attachable: false, stale: true });
  });

  it('keys are unique across the whole list', () => {
    const all = filterCandidates(sources()).map((c) => c.key);
    expect(new Set(all).size).toBe(all.length);
  });
});

describe('names and counts', () => {
  it('the accessible name says what the row is, where, and what Enter does', () => {
    const [, vite] = filterResults(sources(), 'dev')!;
    expect(filterResultAccessibleName(vite)).toBe('vite, working, vite dev, in web. Enter to open.');
    const [note] = filterResults(sources(), 'unreachable')!;
    expect(filterResultAccessibleName(note)).toBe('prod-db unreachable, sessions kept, in data-migration-q4. Enter to reconnect.');
    const [closed] = filterResults(sources(), 'scratch')!;
    expect(filterResultAccessibleName(closed)).toBe('scratch, closed here, 1 agent was working. Enter to reattach.');
  });

  it('counts for the live region', () => {
    expect(matchCountText(0, ' zzz ')).toBe('Nothing matches "zzz".');
    expect(matchCountText(1, 'dev')).toBe('1 match for "dev".');
    expect(matchCountText(3, 'dev')).toBe('3 matches for "dev".');
  });
});
